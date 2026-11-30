using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace Loungepad.Services;

/// <summary>One picture a web image search found. Width/Height are 0 when the engine did not say.</summary>
public record WebImage(string Url, string? Thumb, int Width, int Height, string Site);

/// <summary>What a search came back with: the pictures, the engine that found them, a sentence
/// when there are none, and a note when the engine is not the one asked for.</summary>
public record WebSearchResult(List<WebImage> Images, string Engine, string? Error, string? Note);

/// <summary>
/// The artwork picker's web image search: Bing Images by default, Google Images on request -- the
/// way Playnite's own web search works (Playnite.GoogleImageDownloader, the globe in its Edit
/// dialog). Neither engine answers a plain HTTP request with results, so the search runs in a
/// browser -- a hidden WebView2 controller -- and the results are read out of the finished page.
///
/// **Bing is the default because Google stops answering.** Google treats a fresh, script-driven
/// browser as a robot within a couple of searches (the user's report, Nov 29 2026: a robot check on
/// the third), and nothing on this side gets past that honestly. Bing answered six searches in a row
/// from a headless Edge with no check (Nov 29 2026). A Google search that meets the check is run on
/// Bing instead, and the result says so. Google's own image API (Custom Search JSON) is closed to
/// new users and ends on Jan 1 2027, and Bing's was retired in 2025, so there is no keyed API to
/// fall back to either.
///
/// **Each search is shaped to the slot**, twice: the engine is asked for the shape (Bing's
/// `filterui:aspect-wide/tall/square`, Google's `tbs=iar:w/t/s`, large for a background), and what
/// comes back is checked again against the slot's range (`ShapeFor`), since an engine's filter is
/// loose (Bing's square filter answered with portraits). The picker's own Fit filter then narrows
/// the rest to the theme's box.
///
/// Its own browser profile (`webview2-imagesearch` under Local), so nothing of the engines' --
/// cookies, the consent answer -- is shared with the launcher's page or the store sign-ins, and the
/// page it loads has no bridge to talk to. It may only go to google.* and bing.com, opens no
/// windows, downloads nothing and plays nothing. It runs only when the user presses the tile.
/// </summary>
public sealed class WebImageSearch : IDisposable
{
    private static readonly Regex GoogleResult = new(
        @"\[""(https:\/\/encrypted-[^,]+?)"",\d+,\d+\],\[""(http.+?)"",(\d+),(\d+)\]", RegexOptions.Compiled);

    /// <summary>The shape a slot's pictures come in: the engines' filters, and the range of width
    /// over height and the smallest width kept.</summary>
    public record Shape(string Bing, string Google, double Min, double Max, int MinWidth);

    public static Shape ShapeFor(string slot) => slot switch
    {
        "cover" => new("+filterui:aspect-tall", "iar:t", 0.45, 0.95, 200),
        "square" => new("+filterui:aspect-square", "iar:s", 0.85, 1.18, 200),
        "hero" => new("+filterui:aspect-wide+filterui:imagesize-large", "iar:w,isz:l", 1.5, 5.0, 1000),
        _ => new("+filterui:aspect-wide", "iar:w", 1.3, 2.7, 300),
    };

    private readonly IntPtr _parent;
    private CoreWebView2Environment? _env;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
    private readonly SemaphoreSlim _one = new(1, 1);

    public WebImageSearch(IntPtr parent) => _parent = parent;

    /// <summary>The query a slot searches for unless the user changes it: Playnite's own terms,
    /// with "game" so a title that is also a word ("Celeste", "Inside") finds the game.</summary>
    public static string DefaultQuery(string title, string slot) => slot switch
    {
        "cover" => $"\"{title}\" game cover",
        "square" => $"\"{title}\" game icon",
        "hero" => $"\"{title}\" wallpaper",
        _ => $"\"{title}\" game banner",
    };

    /// <summary>
    /// Searches `engine` ("bing" or "google") for pictures of the slot's shape. UI thread: the
    /// controller is the UI thread's. One search at a time; a second waits for the first.
    /// </summary>
    public async Task<WebSearchResult> SearchAsync(string query, string engine, string slot, CancellationToken ct)
    {
        query = query.Trim();
        engine = engine == "google" ? "google" : "bing";
        if (query.Length == 0 || query.Length > 200) return new(new(), engine, "Type something to search for", null);
        var shape = ShapeFor(slot);
        await _one.WaitAsync(ct);
        try
        {
            await EnsureAsync();
            if (engine == "google")
            {
                var (images, robot) = await GoogleAsync(query, shape, ct);
                if (!robot) return Done(images, "google", query, null);
                Log.Info("Artwork: Google asked for a robot check; searching Bing instead");
                var bing = await BingAsync(query, shape, ct);
                return Done(bing, "bing", query, "Google asked to check this is not a robot, so these are from Bing");
            }
            return Done(await BingAsync(query, shape, ct), "bing", query, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Info($"Artwork: web image search failed: {ex.Message}");
            return new(new(), engine, "The web could not be searched", null);
        }
        finally { _one.Release(); }
    }

    private static WebSearchResult Done(List<WebImage> images, string engine, string query, string? note)
    {
        var name = engine == "google" ? "Google Images" : "Bing Images";
        Log.Info($"Artwork: {name} found {images.Count} for {query}");
        return new(images, engine, images.Count > 0 ? null : $"{name} found nothing of this shape. Try other words", note);
    }

    // ---- Google ----

    private async Task<(List<WebImage> Images, bool Robot)> GoogleAsync(string query, Shape shape, CancellationToken ct)
    {
        var url = "https://www.google.com/search?tbm=isch&hl=en&safe=active&tbs=" + shape.Google + "&q=" + Uri.EscapeDataString(query);
        var state = await LoadGoogleAsync(url, ct);
        // The cookie question some regions get first: refused, as Playnite refuses it, and the
        // search asked again.
        if (state == PageState.Consent)
        {
            await _core!.ExecuteScriptAsync(
                "(() => { const b = [...document.querySelectorAll('button, input[type=submit]')]" +
                ".find(x => /reject|decline|ablehnen|refuser|rechazar/i.test(x.innerText || x.value || ''));" +
                " if (b) b.click(); else if (document.forms[0]) document.forms[0].submit(); })()");
            await Task.Delay(2500, ct);
            state = await LoadGoogleAsync(url, ct);
        }
        if (state == PageState.Robot) return (new(), true);
        var json = await _core!.ExecuteScriptAsync("document.documentElement.outerHTML");
        return (ParseGoogle(JsonSerializer.Deserialize<string>(json) ?? "", shape), false);
    }

    /// <summary>The results in a Google Images page, in its order, each once, of the shape asked.</summary>
    public static List<WebImage> ParseGoogle(string html, Shape? shape = null)
    {
        var flat = html.Replace("\r", "").Replace("\n", "");
        var raw = new List<WebImage>();
        foreach (Match m in GoogleResult.Matches(flat))
        {
            try
            {
                // The match is two JSON arrays; parsed as JSON so the page's escapes (=) are read.
                using var doc = JsonDocument.Parse("[" + m.Value + "]");
                var image = doc.RootElement[1];
                var url = image[0].GetString() ?? "";
                raw.Add(new WebImage(url, doc.RootElement[0][0].GetString(), image[2].GetInt32(), image[1].GetInt32(), SiteOf(url)));
            }
            catch { /* one result the page wrote differently */ }
        }
        return Keep(raw, shape);
    }

    private enum PageState { Results, Consent, Robot }

    /// <summary>
    /// Goes to the address and waits for what the page turns into. Not for NavigationCompleted: the
    /// first page Google sends only asks for JavaScript and then builds the results itself, so the
    /// document is complete long before there is anything in it, and a search started while the last
    /// was still loading would hear that one's cancelled navigation finish. Asked every 300 ms, 12 s.
    /// </summary>
    private async Task<PageState> LoadGoogleAsync(string url, CancellationToken ct)
    {
        _core!.Navigate(url);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(12);
        await Task.Delay(400, ct);
        while (DateTime.UtcNow < until)
        {
            var source = _core.Source ?? "";
            if (source.StartsWith("https://consent.google.", StringComparison.OrdinalIgnoreCase)) return PageState.Consent;
            if (source.Contains("/sorry/", StringComparison.OrdinalIgnoreCase)) return PageState.Robot;
            if (source.StartsWith("https://www.google.", StringComparison.OrdinalIgnoreCase))
            {
                var found = await _core.ExecuteScriptAsync(
                    "(document.documentElement.innerHTML.match(/\\[\"https:\\/\\/encrypted-tbn/g) || []).length");
                if (int.TryParse(found, out var n) && n >= 20) return PageState.Results;
            }
            await Task.Delay(300, ct);
        }
        return PageState.Results;
    }

    // ---- Bing ----

    /// <summary>
    /// Every result on a Bing Images page is an `a.iusc` whose `m` attribute is JSON -- `murl` the
    /// picture, `turl` its thumbnail, `purl` the page it is on -- and its tile carries the size
    /// ("800 × 1061 · jpeg") in a caption shown on hover. textContent, not innerText: innerText leaves
    /// out what is not displayed, which read every size but the backgrounds' as missing. Only the
    /// "3840×2160" form, with no digit after it: a tile's text runs a date, "3840 x 2160" and
    /// "3840×2160" together with no spaces, and a looser pattern read that as 3840 by 21603.
    /// </summary>
    private const string BingRead =
        "const lpRead = a => { let m = {}; try { m = JSON.parse(a.getAttribute('m') || '{}'); } catch (e) {}" +
        " const tile = a.closest('li') || a.parentElement;" +
        " const z = /(\\d{2,5})\\u00d7(\\d{2,5})(?!\\d)/.exec(tile ? tile.textContent : '');" +
        " return [m.murl || '', m.turl || '', z ? +z[1] : 0, z ? +z[2] : 0, m.purl || '']; };";

    /// <summary>
    /// Loads Bing's page for the query in the slot's shape and reads it, then asks for the next three
    /// pages the way the page itself does as it is scrolled (`/images/async?first=…`, from the page,
    /// so with its own cookies): a hidden browser never scrolls into view, so the page's own loader
    /// never runs. About a hundred results; a page that brings nothing ends it.
    /// </summary>
    private async Task<List<WebImage>> BingAsync(string query, Shape shape, CancellationToken ct)
    {
        var q = Uri.EscapeDataString(query);
        var url = "https://www.bing.com/images/search?form=IRFLTR&safeSearch=strict&setlang=en&q=" + q
                  + "&qft=" + shape.Bing;   // ours, written for the URL as it is: Bing reads the + literally
        _core!.Navigate(url);
        var count = await WaitForCountAsync(0, 20, TimeSpan.FromSeconds(12), ct);

        var rows = new List<string>();
        rows.Add(JsonSerializer.Deserialize<string>(await _core.ExecuteScriptAsync(
            "(() => { " + BingRead + " return JSON.stringify([...document.querySelectorAll('a.iusc')].map(lpRead)); })()")) ?? "[]");
        if (count > 0)
        {
            var more = "(() => { " + BingRead + " window.__lpMore = null; (async () => { const out = [];" +
                " try { for (let first = " + Math.Max(count, 35) + ", i = 0; i < 3; i++, first += 35) {" +
                " const r = await fetch('/images/async?q=" + q + "&first=' + first + '&count=35&qft=" + shape.Bing +
                "&form=IRFLTR&safeSearch=strict&mmasync=1', { credentials: 'include' }); if (!r.ok) break;" +
                " const d = new DOMParser().parseFromString(await r.text(), 'text/html');" +
                " const got = [...d.querySelectorAll('a.iusc')].map(lpRead); if (!got.length) break; out.push(...got); } } catch (e) {}" +
                " window.__lpMore = JSON.stringify(out); })(); return 0; })()";
            await _core.ExecuteScriptAsync(more);
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(300, ct);
                var got = JsonSerializer.Deserialize<string?>(await _core.ExecuteScriptAsync("window.__lpMore"));
                if (got is not null) { rows.Add(got); break; }
            }
        }
        var all = new List<WebImage>();
        foreach (var json in rows) all.AddRange(ParseBing(json));
        return Keep(all, shape);
    }

    /// <summary>The page's result count once it reaches `want`, or whatever it is when `wait` runs out.</summary>
    private async Task<int> WaitForCountAsync(int from, int want, TimeSpan wait, CancellationToken ct)
    {
        var until = DateTime.UtcNow + wait;
        var n = from;
        await Task.Delay(300, ct);
        while (DateTime.UtcNow < until)
        {
            if (int.TryParse(await _core!.ExecuteScriptAsync("document.querySelectorAll('a.iusc').length"), out var now)) n = now;
            if (n >= want) break;
            await Task.Delay(300, ct);
        }
        return n;
    }

    /// <summary>Bing's results as BingScript reads them: [image, thumb, width, height, page] each.</summary>
    public static List<WebImage> ParseBing(string json, Shape? shape = null)
    {
        var raw = new List<WebImage>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Array || r.GetArrayLength() < 5) continue;
                var url = r[0].GetString() ?? "";
                var page = r[4].GetString();
                raw.Add(new WebImage(url, r[1].GetString(), r[2].GetInt32(), r[3].GetInt32(), SiteOf(string.IsNullOrEmpty(page) ? url : page)));
            }
        }
        catch { /* a page that wrote nothing readable */ }
        return Keep(raw, shape);
    }

    // ---- shared ----

    /// <summary>
    /// The results worth showing, in order, each once: https pictures with plain URLs (they go into a
    /// style on the page, as for every other source), and of the slot's shape and size when the
    /// engine said what they are. A result with no size is kept; the page measures it.
    /// </summary>
    private static List<WebImage> Keep(List<WebImage> raw, Shape? shape)
    {
        var list = new List<WebImage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            var url = AchievementService.SafeIconUrl(r.Url);
            if (url is null || !seen.Add(url)) continue;
            if (r.Width > 0 && r.Height > 0)
            {
                if (r.Width < 64 || r.Height < 64) continue;
                if (shape is not null)
                {
                    var aspect = (double)r.Width / r.Height;
                    if (aspect < shape.Min || aspect > shape.Max || r.Width < shape.MinWidth) continue;
                }
            }
            list.Add(r with { Url = url, Thumb = AchievementService.SafeIconUrl(r.Thumb) });
            if (list.Count >= 100) break;
        }
        return list;
    }

    private static string SiteOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? Regex.Replace(u.Host, @"^www\.", "") : "";

    private async Task EnsureAsync()
    {
        if (_core is not null) return;
        _env ??= await CoreWebView2Environment.CreateAsync(null, Path.Combine(Paths.LocalDir, "webview2-imagesearch"));
        _controller = await _env.CreateCoreWebView2ControllerAsync(_parent);
        _controller.IsVisible = false;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, 1280, 900);
        _core = _controller.CoreWebView2;
        var s = _core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false;
        s.AreDevToolsEnabled = false;
        s.AreHostObjectsAllowed = false;
        s.IsWebMessageEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        _core.IsMuted = true;
        _core.NewWindowRequested += (_, e) => e.Handled = true;
        _core.DownloadStarting += (_, e) => e.Cancel = true;
        // The two engines, and nothing else: not a result's own page, not a link a script follows.
        _core.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps
                || !Regex.IsMatch(u.Host, @"((^|\.)google\.[a-z.]+|(^|\.)bing\.com)$", RegexOptions.IgnoreCase))
                e.Cancel = true;
        };
    }

    public void Dispose()
    {
        try { _controller?.Close(); } catch { /* closing anyway */ }
        _controller = null;
        _core = null;
    }
}
