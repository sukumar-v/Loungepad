using System.IO;
using System.Net.Http;
using System.Text.Json;
using Loungepad.Models;

namespace Loungepad.Services;

/// <summary>
/// One picture the artwork picker can offer for a slot. `Url` is remote (https, plain characters:
/// it is put into a style on the page); `File` is a name in the covers folder. `Width`/`Height`
/// are what the source says, when it says; the page measures the rest as they load. `Theme` names
/// the theme a pick on this PC was made under.
/// </summary>
public record ArtChoice(string Source, string? Url = null, string? File = null, string? Thumb = null,
    int? Width = null, int? Height = null, string? Label = null, string? Style = null,
    string? Author = null, bool Current = false, string? Theme = null);

/// <summary>
/// The artwork picker's half of the metadata service: every candidate for one of a game's four
/// pictures -- the tile, the box art (cover), the square icon and the background (hero) -- from
/// every source the pass itself uses, gathered on demand for one game. Nothing here assigns
/// anything: the picker shows, the user picks, and the bridge writes the pick as a custom_ file.
///
/// The same identity rules as the pass: Steam by app id (resolved by the exact-title search for a
/// non-Steam game, never for a ROM), SteamGridDB and IGDB by app id when there is one and by the
/// strict title match otherwise. A picker that offered another game's art would be worse than one
/// that offered nothing.
/// </summary>
public partial class MetadataService
{
    /// <summary>Steam's fixed-size store and library assets, per slot. The CDN is asked whether
    /// each exists (newer apps have stopped publishing to these paths). `Instead` names an earlier
    /// entry that, when present, makes this one redundant (the 1x copy of a 2x).</summary>
    private sealed record SteamAsset(string Remote, int W, int H, string Label, int Instead);

    private static readonly Dictionary<string, SteamAsset[]> SteamSlotArt = new()
    {
        ["tile"] = new SteamAsset[]
        {
            new("capsule_616x353.jpg", 616, 353, "Capsule", -1),
            new("header.jpg", 460, 215, "Header", -1),
            new("capsule_467x181.jpg", 467, 181, "Small capsule", -1),
        },
        ["cover"] = new SteamAsset[]
        {
            new("library_600x900_2x.jpg", 600, 900, "Library cover", -1),
            new("library_600x900.jpg", 300, 450, "Library cover", 0),
            new("hero_capsule.jpg", 374, 448, "Store capsule", -1),
        },
        ["hero"] = new SteamAsset[]
        {
            new("library_hero_2x.jpg", 3840, 1240, "Library hero", -1),
            new("library_hero.jpg", 1920, 620, "Library hero", 0),
        },
        ["square"] = Array.Empty<SteamAsset>(),
    };

    /// <summary>The file a slot shows now under a theme: that theme's pick, else the slot's field.</summary>
    public static string? CurrentArtFile(Game g, string slot, string? themeKey = null)
    {
        if (themeKey is not null && g.ThemeArt is { } picks && picks.TryGetValue($"{themeKey}/{slot}", out var mine))
            return mine;
        return slot switch
        {
            "tile" => g.BannerFile,
            "square" => g.SquareFile,
            "hero" => g.HeroFile,
            _ => g.CoverFile,
        };
    }

    /// <summary>
    /// What is already on this PC for the slot: the picture in use under this theme, then the picks
    /// made for the same slot under other themes (offered so a pick can be shared), then the slot's
    /// own field when it is not the one in use. Fetched copies of Steam's and the service's art are
    /// not listed again here -- the same pictures arrive from their sources with names on them.
    /// </summary>
    public static List<ArtChoice> LocalArtChoices(Game g, string slot, string? themeKey)
    {
        var list = new List<ArtChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string? f) => f is not null && System.IO.File.Exists(Path.Combine(Paths.CoversDir, f));
        void Add(ArtChoice c) { if (c.File is not null && Exists(c.File) && seen.Add(c.File)) list.Add(c); }

        var current = CurrentArtFile(g, slot, themeKey);
        if (current is not null)
            Add(new ArtChoice("pc", File: current, Label: IsCustom(current) ? "Your pick" : "In use", Current: true));
        if (g.ThemeArt is { } picks)
            foreach (var (key, file) in picks)
            {
                var cut = key.LastIndexOf('/');
                if (cut <= 0 || key[(cut + 1)..] != slot || key[..cut] == themeKey) continue;
                Add(new ArtChoice("pc", File: file, Label: "Picked under", Theme: key[..cut]));
            }
        var field = CurrentArtFile(g, slot);
        if (field is not null && IsCustom(field)) Add(new ArtChoice("pc", File: field, Label: "Your earlier pick"));
        return list;
    }

    /// <summary>
    /// Every remote candidate, reported a source at a time through `found` as each answers (from
    /// pool threads: marshal before touching the page). Returns when every source has answered or
    /// given up. A source that fails says nothing; the picker simply has less in it.
    /// </summary>
    public async Task ArtChoicesAsync(Game g, string slot, AppSettings settings,
        Action<string, List<ArtChoice>> found, CancellationToken ct)
    {
        // The store's own picture first: it is already known and costs nothing to offer. The
        // Microsoft Store's SuperHeroArt and GOG's backgrounds are 16:9, which is a background (and,
        // whole on a bed, a tile); its posters and box art are covers.
        var store = slot switch { "cover" => g.RemoteCoverUrl, "tile" or "hero" => g.RemoteBackdropUrl, _ => null };
        found("store", AchievementService.SafeIconUrl(store) is { } storeUrl
            ? new List<ArtChoice> { new("store", Url: storeUrl, Label: $"{g.Platform} store") }
            : new());

        var appId = SteamAppId(g);
        if (appId is null && !g.Emulated)
        {
            try
            {
                await PaceStoreAsync(ct);
                appId = await new SteamSearchClient(Http).FindAppIdAsync(g.Title, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { appId = null; }
        }
        IReadOnlyList<int>? platforms = g.Emulated ? EmulatedPlatforms.Find(g.PlatformId)?.IgdbIds : null;

        var endpoint = string.IsNullOrWhiteSpace(settings.MetadataEndpoint) ? MetadataProxyClient.DefaultEndpoint : settings.MetadataEndpoint;
        var proxy = MetadataProxyClient.IsConfigured(endpoint) ? new MetadataProxyClient(Http, endpoint) : null;

        async Task Run(string source, Func<Task<List<ArtChoice>>> work)
        {
            List<ArtChoice> items;
            try { items = await work(); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Info($"Artwork: {source} for {g.Title} failed: {ex.Message}"); items = new(); }
            if (!ct.IsCancellationRequested) found(source, items);
        }

        await Task.WhenAll(
            Run("steam", () => SteamArtChoicesAsync(appId, slot, ct)),
            Run("steamgriddb", () => GridArtChoicesAsync(g, appId, slot, settings, proxy, ct)),
            Run("igdb", () => IgdbArtChoicesAsync(g, appId, platforms, slot, settings, proxy, ct)));
    }

    /// <summary>
    /// Steam's library and store assets for the slot, each checked to exist; for a tile with none of
    /// them, appdetails' header (the one picture newer apps still publish); for a background, the
    /// store page's screenshots too -- 1920x1080 stills of the game itself, which make a background
    /// as well as any key art.
    /// </summary>
    private async Task<List<ArtChoice>> SteamArtChoicesAsync(string? appId, string slot, CancellationToken ct)
    {
        var list = new List<ArtChoice>();
        if (appId is null) return list;
        var entries = SteamSlotArt.TryGetValue(slot, out var e) ? e : Array.Empty<SteamAsset>();
        var urls = entries.Select(x => $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/{x.Remote}").ToArray();
        var exists = await Task.WhenAll(urls.Select(u => ExistsAsync(u, ct)));
        for (var i = 0; i < entries.Length; i++)
        {
            if (!exists[i]) continue;
            if (entries[i].Instead >= 0 && exists[entries[i].Instead]) continue;
            list.Add(new ArtChoice("steam", Url: urls[i], Width: entries[i].W, Height: entries[i].H, Label: entries[i].Label));
        }

        var wantHeader = slot == "tile" && !exists.Take(2).Any(x => x);
        if (wantHeader || slot == "hero")
        {
            await PaceStoreAsync(ct);
            var details = await SteamAppDetailsAsync(appId, wantHeader ? "basic" : "screenshots", ct);
            if (details is { } d)
            {
                using var doc = d.Doc;
                if (wantHeader && d.Data.TryGetProperty("header_image", out var h) && h.ValueKind == JsonValueKind.String
                    && AchievementService.SafeIconUrl(h.GetString()) is { } header)
                    list.Add(new ArtChoice("steam", Url: header, Width: 460, Height: 215, Label: "Header"));
                if (slot == "hero")
                    foreach (var shot in SteamScreenshots(d.Data))
                        if (AchievementService.SafeIconUrl(shot.Url) is { } full)
                            list.Add(new ArtChoice("steam", Url: full, Thumb: AchievementService.SafeIconUrl(shot.Thumb),
                                Width: 1920, Height: 1080, Label: "Screenshot"));
            }
        }
        return list;
    }

    /// <summary>
    /// SteamGridDB's pictures of the slot's shape: grids for a tile, a cover and a square, heroes
    /// for a background. The user's own key when there is one, else the shared service's
    /// /v1/gallery -- and from a service that predates the gallery, its single pick (/v1/art, or
    /// /v1/square for a square).
    /// </summary>
    private static async Task<List<ArtChoice>> GridArtChoicesAsync(Game g, string? appId, string slot,
        AppSettings settings, MetadataProxyClient? proxy, CancellationToken ct)
    {
        List<GridImage>? items = null;
        if (SteamGridDbClient.IsConfigured(settings.SteamGridDbKey))
            items = await new SteamGridDbClient(Http, settings.SteamGridDbKey).ListAsync(g.Title, appId, slot, ct);
        else if (proxy is not null)
        {
            var (list, answered) = await proxy.FindGalleryAsync(g.Title, appId, slot, ct);
            items = list;
            if (!answered && !proxy.Unavailable)
            {
                string? one;
                if (slot == "square") one = (await proxy.FindSquareAsync(g.Title, appId, ct)).Url;
                else
                {
                    var art = await proxy.FindArtAsync(g.Title, appId, ct);
                    one = slot switch { "cover" => art?.Portrait, "hero" => art?.Hero, _ => art?.Tile };
                }
                if (one is not null) items = new List<GridImage> { new() { Url = one } };
            }
        }

        return (items ?? new())
            .Select(i => (Image: i, Url: AchievementService.SafeIconUrl(i.Url)))
            .Where(x => x.Url is not null)
            .Take(60)
            .Select(x => new ArtChoice("steamgriddb", Url: x.Url, Thumb: AchievementService.SafeIconUrl(x.Image.Thumb),
                Width: x.Image.Width, Height: x.Image.Height, Style: CleanStyle(x.Image.Style),
                Author: x.Image.Author is { Length: > 0 and <= 60 } a ? a : null))
            .ToList();
    }

    /// <summary>
    /// IGDB: its one cover for box art; its first artwork (16:9 key art, usually without the logo)
    /// for a tile; and for a background that artwork and the screenshots. IGDB has no squares.
    /// </summary>
    private static async Task<List<ArtChoice>> IgdbArtChoicesAsync(Game g, string? appId, IReadOnlyList<int>? platforms,
        string slot, AppSettings settings, MetadataProxyClient? proxy, CancellationToken ct)
    {
        if (slot == "square") return new();
        IFactsProvider? facts = IgdbClient.IsConfigured(settings.IgdbClientId, settings.IgdbClientSecret)
            ? new IgdbClient(Http, settings.IgdbClientId, settings.IgdbClientSecret)
            : proxy;
        if (facts is null) return new();
        var hit = await facts.FindAsync(g.Title, appId, platforms, ct);
        if (hit is null) return new();

        // IGDB's sizes are in the path: a smaller one for the grid's cell.
        static string? Smaller(string url, string from, string to) { var t = url.Replace(from, to); return t == url ? null : t; }
        var list = new List<ArtChoice>();
        if (slot == "cover")
        {
            if (AchievementService.SafeIconUrl(hit.CoverUrl) is { } c)
                list.Add(new ArtChoice("igdb", Url: c, Thumb: Smaller(c, "/t_cover_big_2x/", "/t_cover_big/"), Label: "Cover"));
            return list;
        }
        if (AchievementService.SafeIconUrl(hit.ArtworkUrl) is { } a)
            list.Add(new ArtChoice("igdb", Url: a, Thumb: Smaller(a, "/t_1080p/", "/t_screenshot_med/"), Label: "Artwork"));
        if (slot == "hero")
            foreach (var s in hit.Screenshots)
                if (AchievementService.SafeIconUrl(s) is { } shot)
                    list.Add(new ArtChoice("igdb", Url: shot, Thumb: Smaller(shot, "/t_1080p/", "/t_screenshot_med/"), Label: "Screenshot"));
        return list;
    }

    private static string? CleanStyle(string? style) =>
        style is { Length: > 0 and <= 24 } s && s.All(c => char.IsAsciiLetterLower(c) || c == '_') ? s : null;

    /// <summary>A HEAD that says whether the CDN really has the file. Steam answers some missing
    /// assets with a tiny placeholder, so a short length counts as missing too.</summary>
    private static async Task<bool> ExistsAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var res = await Http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return false;
            var len = res.Content.Headers.ContentLength;
            return len is null || len > 1024;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>The largest picture the picker will download: far past any real cover or tile.</summary>
    private const long MaxPickedArtBytes = 30L * 1024 * 1024;

    /// <summary>
    /// Downloads a picture the user chose -- from the picker or typed in as a link -- to a temporary
    /// file named with the extension its bytes say it is (a link's path often says nothing, and
    /// WebView2 decodes by the name). Refuses anything that is not a picture: a link to a web page
    /// is the usual mistake, and it must not become a tile. Returns the file, or a sentence for the
    /// user. The caller copies it into place and deletes it.
    /// </summary>
    public static async Task<(string? Path, string? Error)> DownloadPickedArtAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
            return (null, "That is not a web address");
        try
        {
            using var res = await Http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return (null, $"The site answered {(int)res.StatusCode}");
            if (res.Content.Headers.ContentLength > MaxPickedArtBytes) return (null, "That picture is too large");

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxPickedArtBytes) return (null, "That picture is too large");
            }
            var bytes = buffer.ToArray();
            var ext = ImageExtension(bytes);
            if (ext is null) return (null, "That link is not a picture");

            var tmp = Path.Combine(Path.GetTempPath(), $"loungepad-art-{Guid.NewGuid():N}{ext}");
            await System.IO.File.WriteAllBytesAsync(tmp, bytes, ct);
            return (tmp, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Info($"Artwork: {url} failed: {ex.Message}");
            return (null, "The picture could not be downloaded");
        }
    }

    /// <summary>The extension a picture's bytes say it is, or null when they are not one the page
    /// can draw. Read off the magic numbers, never the URL or the content type.</summary>
    public static string? ImageExtension(byte[] b)
    {
        if (b.Length < 16) return null;
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
        if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return ".webp";
        if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return ".gif";
        if (b[0] == 'B' && b[1] == 'M') return ".bmp";
        // AVIF: an ISO box whose brand is avif or avis.
        if (b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p' && b[8] == 'a' && b[9] == 'v' && b[10] == 'i') return ".avif";
        return null;
    }
}
