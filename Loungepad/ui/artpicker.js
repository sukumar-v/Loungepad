"use strict";

/* ============================== the artwork picker ==============================
 *
 * One window for a game's two library pictures: the Tile (landscape, Steam's 1.75:1 capsule
 * shape) and the Cover (portrait box art, 2:3), a tab each, LB and RB between them. Each tab leads
 * with the two ways to bring your own picture -- from this PC, from a link -- and then lists every
 * picture the sources the launcher already uses have for the game: what is on this PC, Steam's
 * library assets, SteamGridDB's grids, IGDB, the game's own store. The host gathers them a source
 * at a time (UiBridge.StartArtChoices, MetadataService.ArtChoicesAsync) and writes the pick as the
 * slot's custom_ file (artApply), which nothing fetched can ever replace.
 *
 * Every candidate is drawn the way the theme in use would draw it, because themes do not agree:
 * Shelf crops a cover into its grid and widens its recents to the picture, Loungepad fits a tile
 * whole into a 1.75:1 box over a blurred bed of itself. The picker does not know any of that by
 * name. It reads it off the library as drawn (artLook): the box one of the library's own pictures
 * of that kind sits in, its size and corners, whether the sharp layer is cropped or fitted, the bed
 * under it with its blur, and whether the box grows with the picture. Then each candidate is drawn
 * at that box's real size, scaled down -- so a blur, a corner and a crop look as they will.
 *
 * The state is `artPick`, declared in app.js (read there while it boots).
 */

/* Every picture a game has that a theme can draw. The window shows a tab for each one the theme in
   use actually draws in its library (artTabs), plus the background, which every theme hangs
   behind the library or the game's page before the trailer starts. */
const ART_SLOTS = [
  { slot: "tile", name: "Tile" },
  { slot: "cover", name: "Box art" },
  { slot: "square", name: "Icon" },
  { slot: "hero", name: "Background" },
];
const ART_LIBRARY_SLOTS = ["tile", "cover", "square"];

const ART_SOURCES = [
  { id: "link", name: "From a link" },
  { id: "pc", name: "On this PC" },
  { id: "steam", name: "Steam" },
  { id: "steamgriddb", name: "SteamGridDB" },
  { id: "igdb", name: "IGDB" },
  { id: "store", name: "Store" },
  { id: "web", name: "Web search" },
];

/* The engine the web search tile uses: Bing unless Google is picked under X. Bing is the default
   because Google asks a script-driven browser to prove it is not a robot within a couple of searches
   (WebImageSearch on the host, which also falls back to Bing when that happens). Kept for the
   session, across games and tabs. */
let artWebEngine = "bing";
function artEngineName(e) { return e === "google" ? "Google Images" : "Bing Images"; }

/* The words a web search starts from, per slot: Playnite's own (WebImageSearch.DefaultQuery
   on the host says the same; the host's is what is searched, this is only shown on the tile). */
function artDefaultQuery(title, slot) {
  return slot === "cover" ? `"${title}" game cover` : slot === "square" ? `"${title}" game icon`
    : slot === "hero" ? `"${title}" wallpaper` : `"${title}" game banner`;
}

const ART_STYLES = { alternate: "Alternate", blurred: "Blurred", white_logo: "White logo", material: "Material", no_logo: "No logo" };

/* The shape each slot is when a theme does not draw it at all: Steam's capsule, box art, an icon,
   and the screen. */
const ART_DEFAULT_BOX = { tile: { w: 300, h: 172 }, cover: { w: 174, h: 261 }, square: { w: 200, h: 200 }, hero: { w: 1920, h: 1080 } };

/* The size of a grid cell's picture, by the box's shape. */
const ART_CELL_W = { tile: 278, cover: 160, square: 160, hero: 278 };

/* Natural sizes of the candidates, by URL: a number pair, or "fail". */
const artPickSizes = new Map();
const artPickWaiting = new Map();

/* "tile", "box art", "icon", "background": the slot as a sentence names it. */
function artSlotWord(slot) {
  return slot === "cover" ? "box art" : slot === "square" ? "icon" : slot === "hero" ? "background" : "tile";
}

/* A theme's display name from its key ("shelf" for none). */
function artThemeNameOf(key) {
  if (!key || key === "shelf") return "Shelf";
  const t = (S.themes || []).find(x => String(x.id).toLowerCase() === key);
  return t ? t.name : key;
}

function artThemeName() {
  const id = S.settings && S.settings.theme;
  if (!id) return "Shelf";
  const t = (S.themes || []).find(x => x.id === id);
  return t ? t.name : "this theme";
}

/* ------------------------------------------------------------------ the theme's look */

/*
 * How the current theme draws one slot in the library, read off the library itself.
 *
 * A picture is known to be a tile or a cover by its URL: games whose tile and cover are different
 * files say which is which. The first library element carrying one of the slot's URLs is the one
 * read, the game's own if it is drawn. Its box is the element itself when the picture is its own
 * background, and its parent when it is a layer over a bed (applyArt's .art-top over .art-bed, or a
 * theme's own pair, Loungepad's .tv-img over .tv-bed). Returns null when the theme does not draw the
 * slot in the library at all.
 */
function artLook(slot, game) {
  if (slot === "hero") return artBackdropLook();
  const lib = $("screen-library");
  if (!lib) return null;
  // Which slot each URL is. A URL two slots share -- a tile falling back to the cover -- says
  // nothing about either, so it is left out.
  const kind = new Map();
  const note = (g) => {
    if (!g) return;
    const urls = { tile: g.bannerFile || pickedArt(g, "tile") ? bannerUrl(g) : null, cover: coverUrl(g), square: squareUrl(g) };
    for (const [s, u] of Object.entries(urls)) {
      if (!u) continue;
      kind.set(u, kind.has(u) && kind.get(u) !== s ? "?" : s);
    }
  };
  note(game);
  S.games.forEach(note);
  const own = slot === "tile" ? bannerUrl(game) : slot === "square" ? squareUrl(game) : coverUrl(game);

  let pick = null, ownDrawn = false;
  for (const el of lib.querySelectorAll("[style*='background-image']")) {
    const url = artUrlOfStyle(el);
    if (!url || kind.get(url) !== slot || !el.offsetWidth || !el.offsetHeight) continue;
    // A blurred picture with no sharp twin is a theme's backdrop for something else (Nova draws a
    // game's tile blurred under its logo when it has no icon), not where the slot is shown.
    const twin = el.parentElement && [...el.parentElement.children].some(x => x !== el && artUrlOfStyle(x) === url);
    if (!twin && /blur/.test(getComputedStyle(el).filter)) continue;
    // The largest drawing, the game's own first: Nova draws an icon at 58px in its recents and at
    // 200 under the highlight, and the big one is the one worth judging a picture by.
    const isOwn = url === own;
    if (!pick || (isOwn && !ownDrawn) || (isOwn === ownDrawn && el.offsetWidth * el.offsetHeight > pick.offsetWidth * pick.offsetHeight)) {
      pick = el;
      ownDrawn = ownDrawn || isOwn;
    }
  }
  if (!pick) return null;

  const url = artUrlOfStyle(pick);
  const twins = [...(pick.parentElement ? pick.parentElement.children : [])]
    .filter(x => x !== pick && artUrlOfStyle(x) === url);
  let sharp = pick, bed = null, box = pick;
  if (twins.length) {
    const pair = [pick, ...twins].sort((a, b) => a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1);
    bed = pair[0];
    sharp = pair[pair.length - 1];
    box = pick.parentElement;
  }

  const cs = getComputedStyle(box);
  const sharpCs = getComputedStyle(sharp);
  const bedCs = bed ? getComputedStyle(bed) : null;
  // The corners: the box's own, or the first ancestor that clips it (Shelf's grid tile rounds the
  // tile and the art inside is a plain rectangle).
  let radius = cs.borderRadius;
  for (let p = box.parentElement, i = 0; p && i < 2 && parseFloat(radius) === 0; p = p.parentElement, i++) {
    const pcs = getComputedStyle(p);
    if (pcs.overflow !== "visible" && parseFloat(pcs.borderRadius) > 0 && Math.abs(p.offsetWidth - box.offsetWidth) < 4) radius = pcs.borderRadius;
  }

  const managed = artTargets.has(box);
  return {
    slot, found: true, own: ownDrawn,
    w: box.offsetWidth, h: box.offsetHeight,
    widen: artWiden(box),
    radius,
    bg: cs.backgroundColor,
    // Fitted per picture (applyArt with no fit given), or fixed by the theme's CSS.
    mode: managed ? (artTargets.get(box) || "auto") : (/contain/.test(sharpCs.backgroundSize) ? "contain" : /cover/.test(sharpCs.backgroundSize) ? "cover" : "stretch"),
    sharp: { size: sharpCs.backgroundSize, pos: sharpCs.backgroundPosition, filter: sharpCs.filter, opacity: sharpCs.opacity, inset: managed ? 0 : artInset(sharp, box) },
    bed: bedCs ? { size: bedCs.backgroundSize, pos: bedCs.backgroundPosition, filter: bedCs.filter, transform: bedCs.transform, opacity: bedCs.opacity, inset: artInset(bed, box) } : null,
    // applyArt's own bed is made only for a picture that does not fit; read its look off any the
    // library has, else the classes in app.css draw it.
    managedBed: managed ? artManagedBed(lib) : null,
  };
}

function artUrlOfStyle(el) {
  const m = /url\(["']?([^"')]+)["']?\)/.exec(el.style.backgroundImage || "");
  return m ? m[1].replace(/\?r=\d+$/, "") : null;
}

/* Where a layer sits inside its box, in px from each edge (a theme can inset its art). */
function artInset(el, box) {
  const a = el.getBoundingClientRect(), b = box.getBoundingClientRect();
  if (!b.width) return 0;
  const k = box.offsetWidth / b.width;   // rects are on screen, sizes are in the page's own px
  // A scaled bed reaches past the box: that is its transform, not an inset.
  const t = getComputedStyle(el).transform;
  if (t && t !== "none") return 0;
  return [a.top - b.top, b.right - a.right, b.bottom - a.bottom, a.left - b.left].map(v => Math.round(v * k)).join("px ") + "px";
}

function artManagedBed(lib) {
  const bed = lib.querySelector(".art-bed");
  if (!bed) return null;
  const cs = getComputedStyle(bed);
  return { size: cs.backgroundSize, pos: cs.backgroundPosition, filter: cs.filter, transform: cs.transform, opacity: cs.opacity };
}

/* Whether the box grows with its picture (Shelf's recents: 172 tall and 1.745 to 2.2 times as
   wide). Asked by trying: --art-aspect is what applyArt writes, so it is set very low and very
   high, the width read each time, and put back -- with transitions held, or the width read would
   be where an animation starts. */
function artWiden(box) {
  const prev = box.style.getPropertyValue("--art-aspect");
  const prevT = box.style.transition;
  box.style.transition = "none";
  box.style.setProperty("--art-aspect", "0.1");
  const lo = box.offsetWidth;
  box.style.setProperty("--art-aspect", "20");
  const hi = box.offsetWidth;
  if (prev) box.style.setProperty("--art-aspect", prev); else box.style.removeProperty("--art-aspect");
  void box.offsetWidth;
  box.style.transition = prevT;
  const h = box.offsetHeight;
  return hi - lo > 2 && h ? { min: lo / h, max: hi / h } : null;
}

/* The look for a slot the theme does not draw: the slot's own shape, fitted the way applyArt
   fits anything (cropped if portrait, whole over a bed if landscape and off). */
function artDefaultLook(slot) {
  if (slot === "hero") return artBackdropLook();
  const d = ART_DEFAULT_BOX[slot];
  return { slot, found: false, w: d.w, h: d.h, widen: null, radius: "12px", bg: "var(--surface)", mode: "auto", sharp: null, bed: null, managedBed: null };
}

/* The background is not a box in the library: it is #backdrop, the whole screen, with a sharp
   layer the theme places and shapes (a band across the top in Loungepad, a dim wash in Shelf) and
   a blurred copy of the picture under it. Its preview is a copy of the live #backdrop itself
   (artBackdropRender), so it is whatever the theme makes of it. */
function artBackdropLook() {
  return { slot: "hero", found: true, own: false, backdrop: true, w: 1920, h: 1080, widen: null, radius: "0px", bg: "var(--bg)", mode: "cover", sharp: null, bed: null, managedBed: null };
}

/*
 * The background as the theme draws it: a copy of #backdrop with the picture put in, the film and
 * the second crossfade layer taken out, laid in a box the size of the screen and scaled. #backdrop
 * is position: fixed, and inside a transformed box a fixed element is placed against that box, so
 * the copy fills it as the original fills the screen. The copy keeps the id: the themes style it
 * by id (body:has(...) #backdrop::before), and getElementById still finds the original, which comes
 * first in the document. Only the large preview is drawn this way -- every cell copying a screen of
 * blurred layers would be dozens of full-screen filters -- and the cells show the picture cropped
 * to the screen's shape.
 */
function artBackdropRender(url, size, scale) {
  const outer = document.createElement("div");
  outer.className = "ap-frame";
  outer.style.width = `${Math.round(1920 * scale)}px`;
  outer.style.height = `${Math.round(1080 * scale)}px`;
  const box = document.createElement("div");
  box.className = "ap-box ap-screen";
  box.style.width = "1920px";
  box.style.height = "1080px";
  box.style.transform = `scale(${scale})`;
  outer.appendChild(box);
  const live = document.getElementById("backdrop");
  if (!live) return outer;
  const copy = live.cloneNode(true);
  copy.querySelectorAll("video, .trailer-yt").forEach(n => n.remove());
  const layers = [...copy.querySelectorAll(".bd")];
  layers.forEach(l => { l.removeAttribute("id"); l.classList.remove("visible"); l.style.backgroundImage = "none"; });
  const front = layers[0];
  if (url && front) {
    front.style.backgroundImage = cssUrl(url);
    if (size) front.style.setProperty("--art-aspect", (size.w / size.h).toFixed(4));
    front.classList.add("visible");
    copy.style.setProperty("--bd-image", cssUrl(url));
    copy.classList.add("has-art");
  } else {
    copy.style.removeProperty("--bd-image");
    copy.classList.remove("has-art");
  }
  // A theme may hide the backdrop where the picker was opened from (Nova's game list does).
  copy.style.display = "block";
  copy.style.filter = "none";
  box.appendChild(copy);
  return outer;
}

/* The box a picture of this shape gets: the look's own, or as wide as the picture where it grows. */
function artBoxSize(look, aspect) {
  if (!look.widen || !aspect) return { w: look.w, h: look.h };
  const a = Math.max(look.widen.min, Math.min(look.widen.max, aspect));
  return { w: Math.round(look.h * a), h: look.h };
}

/* What the theme does with a picture of this shape: fitted whole, cropped, or stretched. */
function artModeFor(look, aspect, box) {
  if (look.mode !== "auto") return look.mode;
  const boxA = box.w / box.h;
  if (!aspect || boxA <= 1.2) return "cover";
  const off = aspect / boxA;
  return (off > 1 ? off : 1 / off) > ART_FIT_TOLERANCE ? "contain" : "cover";
}

/* In words, for the caption and the Fit filter: { kind: exact|bed|crop|stretch, text }. */
function artFitInfo(look, aspect) {
  if (!aspect || look.backdrop) return { kind: "unknown", text: "" };
  const box = artBoxSize(look, aspect);
  const boxA = box.w / box.h;
  const off = aspect / boxA;
  const r = off > 1 ? off : 1 / off;
  const theme = artThemeName();
  const what = artSlotWord(look.slot);
  if (r <= ART_FIT_TOLERANCE) return { kind: "exact", text: look.widen && boxA > look.widen.min + 0.02
    ? `Fits ${theme}'s ${what} exactly: the box widens to it`
    : `Fits ${theme}'s ${what} exactly` };
  const mode = artModeFor(look, aspect, box);
  const share = Math.round((1 - 1 / r) * 100);
  if (mode === "contain") return { kind: "bed", text: `Whole, with a blurred edge ${off > 1 ? "above and below" : "at the sides"} (${share}% of the box)` };
  if (mode === "stretch") return { kind: "stretch", text: `Stretched ${share}% to fill the box` };
  return { kind: "crop", text: `${share}% is cut off ${off > 1 ? "the sides" : "the top and bottom"}` };
}

/* ------------------------------------------------------------------ drawing a candidate */

function cssUrl(u) { return `url("${String(u).replace(/["\\\n\r]/g, c => encodeURIComponent(c))}")`; }

/*
 * One picture as the theme draws it: a box at the look's real size, scaled by `scale`, with the
 * sharp layer and, where the theme has one, the bed under it. Built at full size and scaled, so a
 * 16px blur and a 14px corner stay what they are relative to the picture.
 */
function artRender(look, url, size, scale) {
  const aspect = size && size.w && size.h ? size.w / size.h : 0;
  const box = artBoxSize(look, aspect);
  const outer = document.createElement("div");
  outer.className = "ap-frame";
  outer.style.width = `${Math.round(box.w * scale)}px`;
  outer.style.height = `${Math.round(box.h * scale)}px`;
  outer.style.borderRadius = `${(parseFloat(look.radius) || 0) * scale}px`;   // the highlight's ring follows the corners
  const el = document.createElement("div");
  el.className = "ap-box";
  el.style.width = `${box.w}px`;
  el.style.height = `${box.h}px`;
  el.style.transform = `scale(${scale})`;
  el.style.borderRadius = look.radius;
  el.style.backgroundColor = look.bg;
  outer.appendChild(el);
  if (!url) return outer;
  const img = cssUrl(url);

  const layer = (spec, cls) => {
    const d = document.createElement("div");
    d.className = cls;
    d.style.backgroundImage = img;
    if (spec) {
      d.style.backgroundSize = spec.size;
      d.style.backgroundPosition = spec.pos;
      if (spec.filter && spec.filter !== "none") d.style.filter = spec.filter;
      if (spec.transform && spec.transform !== "none") d.style.transform = spec.transform;
      if (spec.opacity && spec.opacity !== "1") d.style.opacity = spec.opacity;
      if (spec.inset) d.style.inset = spec.inset;
    }
    el.appendChild(d);
    return d;
  };

  const mode = artModeFor(look, aspect, box);
  if (look.mode === "auto" || look.sharp === null) {
    // applyArt's rules: cropped into the box, or whole on a bed when it is a landscape box and off.
    if (mode === "contain") { layer(look.managedBed, "art-bed"); layer(null, "art-top"); }
    else { const d = layer(null, "ap-cover"); d.style.backgroundSize = "cover"; }
  } else {
    if (look.bed) layer(look.bed, "ap-layer");
    layer(look.sharp, "ap-layer");
  }
  return outer;
}

/* ------------------------------------------------------------------ loading */

/* The natural size of a picture, once. Pictures off the launcher's own data host go through the
   tile queue (it drops requests that arrive all at once); anything else loads directly. */
function artMeasure(url, done) {
  const known = artPickSizes.get(url);
  if (known) { done(known === "fail" ? null : known); return; }
  if (artPickWaiting.has(url)) { artPickWaiting.get(url).push(done); return; }
  artPickWaiting.set(url, [done]);
  const finish = (size) => {
    artPickSizes.set(url, size || "fail");
    const cbs = artPickWaiting.get(url) || [];
    artPickWaiting.delete(url);
    cbs.forEach(cb => { try { cb(size); } catch (e) { console.error(e); } });
  };
  if (/^https:\/\/loungepad\.data\//.test(url)) {
    queueArt(url, (src, w, h) => finish(src && w && h ? { w, h } : null));
    return;
  }
  const probe = new Image();
  probe.onload = () => finish(probe.naturalWidth ? { w: probe.naturalWidth, h: probe.naturalHeight } : null);
  probe.onerror = () => finish(null);
  probe.src = url;
}

/* ------------------------------------------------------------------ state */

function artItemUrl(it) { return it.file ? artUrl(it.file) : it.url; }
function artThumbUrl(it) { return it.thumb || artItemUrl(it); }

/* The size a candidate is known to be: what its source said, else what loaded. */
function artItemSize(it) {
  if (it.width && it.height) return { w: it.width, h: it.height };
  const s = artPickSizes.get(artThumbUrl(it));
  return s && s !== "fail" ? s : null;
}

function artCurrentFile(g, slot) {
  if (!g) return null;
  return pickedArt(g, slot) || (slot === "tile" ? g.bannerFile : slot === "square" ? g.squareFile : slot === "hero" ? g.heroFile : g.coverFile);
}

/* The tabs: each picture the theme in use draws in its library, in ART_SLOTS' order, then the
   background, which every theme shows. A theme that draws none of the three as far as the probe
   can tell (a library not drawn yet) gets the tile and the box art. */
function artTabs(looks) {
  const drawn = ART_LIBRARY_SLOTS.filter(s => looks[s]);
  return [...(drawn.length ? drawn : ["tile", "cover"]), "hero"];
}

function openArtPicker(gameId, slot) {
  const g = gameById(gameId);
  if (!g) return;
  const looks = { hero: artBackdropLook() };
  ART_LIBRARY_SLOTS.forEach(s => { looks[s] = artLook(s, g); });
  const tabs = artTabs(looks);
  // First the picture this game's own tile shows, so Nova opens on the icon and Loungepad on the
  // tile; else the first the theme draws.
  if (!slot || !tabs.includes(slot)) slot = tabs.find(s => looks[s] && looks[s].own) || tabs[0];
  artPick = {
    gameId, slot, looks, tabs,
    theme: themeArtKey(),  // the theme the picks go under: the one in use when the window opened
    items: [],            // every candidate of the slot that is up: { id, source, url, file, thumb, width, height, label, style, author, current, theme }
    nextId: 1,
    done: false,
    busy: false,
    applied: null,        // the item id last applied in this tab
    filters: { source: "all", fit: "any", style: "any" },
    focus: "act:device",
    web: null,            // this tab's web search: { query, engine, searching, error }
  };
  showOverlay("overlay-art");
  artAsk();
  renderArtPicker(true);
}

function closeArtPicker() {
  if (!artPick) return;
  artPick = null;
  send({ cmd: "artChoicesStop" });
  hideOverlay("overlay-art");
  repaintFocus();
}

function artAsk() {
  artPick.items = [];
  artPick.done = false;
  artPick.applied = null;
  artPick.web = null;
  send({ cmd: "artChoices", id: artPick.gameId, slot: artPick.slot, theme: artPick.theme });
}

function artSwitchTab(dir) {
  const tabs = artPick.tabs;
  const i = Math.max(0, tabs.indexOf(artPick.slot));
  artSetTab(tabs[(i + dir + tabs.length) % tabs.length]);
}

function artSetTab(slot) {
  if (!artPick || artPick.slot === slot) return;
  artPick.slot = slot;
  artPick.focus = "act:device";
  // A source or style picked for one tab may have nothing in the other; the fit carries over,
  // except onto the background, which has no fit to filter by.
  artPick.filters.source = "all";
  artPick.filters.style = "any";
  if (slot === "hero") artPick.filters.fit = "any";
  artAsk();
  renderArtPicker(true);
}

function artLookNow() {
  return artPick.looks[artPick.slot] || artDefaultLook(artPick.slot);
}

/* The host's answer, a source at a time. */
function onArtChoices(m) {
  if (!artPick || m.id !== artPick.gameId || m.slot !== artPick.slot) return;
  if (m.done) { artPick.done = true; renderArtPicker(); return; }
  // A new search replaces the last one's pictures.
  if (m.replace) artPick.items = artPick.items.filter(it => it.source !== m.source);
  const seen = new Set(artPick.items.map(it => it.file || it.url));
  for (const raw of m.items || []) {
    const key = raw.file || raw.url;
    if (!key || seen.has(key)) continue;
    seen.add(key);
    artPick.items.push({ ...raw, source: raw.source || m.source, id: artPick.nextId++ });
  }
  renderArtPicker();
}

function onArtApplied(m) {
  if (!artPick || m.id !== artPick.gameId || m.slot !== artPick.slot) return;
  artPick.busy = false;
  const it = artPick.items.find(x => x.id === artPick.pending);
  artPick.applied = it ? it.id : null;
  artPick.pending = null;
  // A picture brought from outside the list -- the device dialog -- joins it, so it can be seen.
  if (!it && m.file && !artPick.items.some(x => x.file === m.file)) {
    artPick.items.unshift({ id: artPick.nextId++, source: "pc", file: m.file, label: "Your pick" });
    artPick.applied = artPick.items[0].id;
  }
  if (artPick.applied) artPick.focus = "art:" + artPick.applied;
  toast(`${cap(artSlotWord(artPick.slot))} changed for ${artThemeName()}`);
  renderArtPicker();
}

function cap(w) { return w ? w[0].toUpperCase() + w.slice(1) : w; }

/* A web search started or ended. On results, the highlight goes to the first of them. A note says
   the engine answering is not the one asked (Google's robot check sends a search to Bing). */
function onArtWebSearch(m) {
  if (!artPick || m.id !== artPick.gameId || m.slot !== artPick.slot) return;
  artPick.web = { query: m.query, engine: m.engine || artWebEngine, searching: !!m.searching, error: m.error || null };
  if (!m.searching) {
    if (m.error) toast(m.error);
    else if (m.note) toast(m.note, 4200);
    const first = artPick.items.find(it => it.source === "web");
    if (first) {
      // A source filter that hides the results would make the search look empty.
      if (artPick.filters.source !== "all" && artPick.filters.source !== "web") artPick.filters.source = "all";
      artPick.focus = "art:" + first.id;
    }
  }
  renderArtPicker();
}

function onArtBusy(m) {
  if (!artPick || m.id !== artPick.gameId) return;
  artPick.busy = !!m.busy;
  paintArtFocus();
}

/* Which item is in use now: the one applied in this tab, else the file the game names. */
function artInUse(it) {
  if (artPick.applied) return it.id === artPick.applied;
  return !!it.file && it.file === artCurrentFile(gameById(artPick.gameId), artPick.slot);
}

/* ------------------------------------------------------------------ filters */

function artVisibleItems() {
  const f = artPick.filters, look = artLookNow();
  return artPick.items.filter(it => {
    if (f.source !== "all" && it.source !== f.source) return false;
    if (f.style !== "any" && it.style !== f.style) return false;
    if (f.fit !== "any") {
      const size = artItemSize(it);
      if (!size) return false;      // not known yet: shown once it has loaded and qualifies
      const k = artFitInfo(look, size.w / size.h).kind;
      if (f.fit === "exact" && k !== "exact") return false;
      if (f.fit === "whole" && k !== "exact" && k !== "bed") return false;
    }
    return true;
  });
}

function artFilterLabel(kind) {
  const f = artPick.filters;
  if (kind === "source") return f.source === "all" ? "All sources" : (ART_SOURCES.find(s => s.id === f.source) || {}).name || f.source;
  if (kind === "fit") return f.fit === "any" ? "Any fit" : f.fit === "exact" ? `Exact fit for ${artThemeName()}` : "Nothing cut off";
  return f.style === "any" ? "Any style" : ART_STYLES[f.style] || f.style;
}

function openArtFilters() {
  const rows = [{ label: "Source", icon: "store", summary: artFilterLabel("source"), action: () => artFilterChoice("source") }];
  // The background has no box to fit: it is the screen, shaped by the theme.
  if (artPick.slot !== "hero") rows.push({ label: `Fit in ${artThemeName()}`, icon: "image", summary: artFilterLabel("fit"), action: () => artFilterChoice("fit") });
  if (artPick.items.some(it => it.style)) rows.push({ label: "SteamGridDB style", icon: "filter", summary: artFilterLabel("style"), action: () => artFilterChoice("style") });
  rows.push({ label: "Web search engine", icon: "search", summary: artEngineName(artWebEngine), action: () => artEngineChoice() });
  rows.push({ label: "Clear filters", icon: "x", action: () => { artPick.filters = { source: "all", fit: "any", style: "any" }; renderArtPicker(true); } });
  openChoice("Filter artwork", rows);
}

function artFilterChoice(kind) {
  const f = artPick.filters;
  const count = (pred) => artPick.items.filter(pred).length;
  let items;
  if (kind === "source") {
    items = [{ label: "All sources", sub: `${artPick.items.length}`, radio: true, checked: f.source === "all", action: () => { f.source = "all"; renderArtPicker(true); } }];
    ART_SOURCES.forEach(s => {
      const n = count(it => it.source === s.id);
      if (n || f.source === s.id) items.push({ label: s.id === "store" ? storeSourceName() : s.name, sub: `${n}`, radio: true, checked: f.source === s.id, action: () => { f.source = s.id; renderArtPicker(true); } });
    });
  } else if (kind === "fit") {
    const theme = artThemeName();
    items = [
      { label: "Any fit", radio: true, checked: f.fit === "any", action: () => { f.fit = "any"; renderArtPicker(true); } },
      { label: `Exact fit for ${theme}`, sub: "No blurred edge, nothing cut off", radio: true, checked: f.fit === "exact", action: () => { f.fit = "exact"; renderArtPicker(true); } },
      { label: "Nothing cut off", sub: `Fits exactly, or whole with ${theme}'s blurred edge`, radio: true, checked: f.fit === "whole", action: () => { f.fit = "whole"; renderArtPicker(true); } },
    ];
  } else {
    items = [{ label: "Any style", radio: true, checked: f.style === "any", action: () => { f.style = "any"; renderArtPicker(true); } }];
    Object.keys(ART_STYLES).forEach(s => {
      const n = count(it => it.style === s);
      if (n || f.style === s) items.push({ label: ART_STYLES[s], sub: `${n}`, radio: true, checked: f.style === s, action: () => { f.style = s; renderArtPicker(true); } });
    });
  }
  openChoice(kind === "source" ? "Source" : kind === "fit" ? `Fit in ${artThemeName()}` : "SteamGridDB style", items, { onBack: openArtFilters });
}

/* Bing or Google for the web search tile. Changing it with results up searches again with the
   same words, so the list on screen is always the engine named. */
function artEngineChoice() {
  const pick = (e) => {
    artWebEngine = e;
    const w = artPick && artPick.web;
    if (w && !w.searching) send({ cmd: "artWebSearch", id: artPick.gameId, slot: artPick.slot, query: w.query, engine: e });
    renderArtPicker(true);
  };
  openChoice("Web search engine", [
    { label: "Bing Images", sub: "Answers search after search", radio: true, checked: artWebEngine === "bing", action: () => pick("bing") },
    { label: "Google Images", sub: "May ask to check you are not a robot after a few searches; Bing answers instead", radio: true, checked: artWebEngine === "google", action: () => pick("google") },
  ], { onBack: openArtFilters });
}

function storeSourceName() {
  const g = artPick && gameById(artPick.gameId);
  return g ? `${g.platform} store` : "Store";
}

/* ------------------------------------------------------------------ rendering */

/* The tiles that are not pictures: from this PC, from a link, a web image search, and back to
   the fetched art once a picture of the user's own is in use under this theme. */
function artActions() {
  const g = gameById(artPick.gameId);
  const acts = [
    { key: "device", icon: "folder", name: "From this PC", sub: "Choose a picture file" },
    { key: "link", icon: "globe", name: "From a link", sub: "Paste or type an image address" },
  ];
  const w = artPick.web;
  acts.push(w && w.searching ? { key: "web", icon: "search", name: "Searching…", sub: `${artEngineName(w.engine)}: ${w.query}` }
    : w ? { key: "web", icon: "search", name: "Search other words", sub: `Last: ${w.query}` }
    : { key: "web", icon: "search", name: "Search the web", sub: `${artEngineName(artWebEngine)}: ${artDefaultQuery(g.title, artPick.slot)}` });
  if (pickedArt(g, artPick.slot) || isCustomArt(artCurrentFile(g, artPick.slot)))
    acts.push({ key: "reset", icon: "refresh", name: "Use the fetched art", sub: `Drop your pick for ${artThemeName()}` });
  return acts;
}

function renderArtPicker(rebuild) {
  if (!artPick) return;
  const g = gameById(artPick.gameId);
  if (!g) { closeArtPicker(); return; }
  const look = artLookNow();

  $("artTitle").textContent = `ARTWORK · ${g.title.toUpperCase()}`;
  const tabs = $("artTabs");
  const tabsHtml = `<span class="btn-slot" data-btn="LB"></span>` +
    ART_SLOTS.filter(s => artPick.tabs.includes(s.slot)).map(s => `<div class="art-tab${s.slot === artPick.slot ? " on" : ""}" data-art-tab="${s.slot}">${esc(s.name)}</div>`).join("") +
    `<span class="btn-slot" data-btn="RB"></span>`;
  if (tabs.__html !== tabsHtml) { tabs.innerHTML = tabsHtml; tabs.__html = tabsHtml; paintButtons(tabs); }

  // The filters in force, as chips; clicking one opens its list.
  const f = artPick.filters;
  const chips = ["source"].concat(artPick.slot === "hero" ? [] : ["fit"]).concat(artPick.items.some(it => it.style) ? ["style"] : [])
    .map(k => `<div class="art-chip${(k === "source" && f.source !== "all") || (k === "fit" && f.fit !== "any") || (k === "style" && f.style !== "any") ? " on" : ""}" data-art-chip="${k}">${esc(artFilterLabel(k))}</div>`).join("");
  const filtersHtml = `<span class="btn-slot" data-btn="X"></span>${chips}`;
  const filtersEl = $("artFilters");
  if (filtersEl.__html !== filtersHtml) { filtersEl.innerHTML = filtersHtml; filtersEl.__html = filtersHtml; paintButtons(filtersEl); }

  const grid = $("artGrid");
  const visible = artVisibleItems();
  const shape = [artPick.slot, artActions().map(a => a.key + ":" + a.name + ":" + a.sub).join(","), visible.map(it => it.id + (artInUse(it) ? "*" : "")).join(","), artPick.done ? 1 : 0].join("|");
  if (rebuild || grid.__shape !== shape) {
    const keep = rebuild ? 0 : grid.scrollTop;
    grid.innerHTML = "";
    grid.dataset.slot = artPick.slot;
    const cellW = ART_CELL_W[artPick.slot];
    const cellH = Math.round(cellW * look.h / look.w);
    grid.style.setProperty("--ap-cell-w", `${cellW}px`);
    grid.style.setProperty("--ap-cell-h", `${cellH}px`);

    const head = (text) => { const h = document.createElement("div"); h.className = "art-head-row mono"; h.textContent = text; grid.appendChild(h); };
    head("ADD YOUR OWN");
    for (const a of artActions()) {
      const cell = document.createElement("div");
      cell.className = "art-cell art-act";
      cell.dataset.focusable = "";
      cell.dataset.focusKey = "act:" + a.key;
      cell.innerHTML = `<div class="art-act-box" style="height:${cellH}px">${iconSvg(a.icon)}<span class="art-act-name">${esc(a.name)}</span><span class="art-act-sub">${esc(a.sub)}</span></div>`;
      grid.appendChild(cell);
    }

    let lastSource = null;
    for (const it of visible) {
      if (it.source !== lastSource) {
        lastSource = it.source;
        const n = visible.filter(x => x.source === it.source).length;
        const name = it.source === "store" ? storeSourceName() : it.source === "web" ? artEngineName(it.engine) : (ART_SOURCES.find(s => s.id === it.source) || { name: it.source }).name;
        head(`${name.toUpperCase()}${n > 1 ? ` · ${n}` : ""}`);
      }
      grid.appendChild(artCell(it, look, cellW, cellH));
    }

    const status = document.createElement("div");
    status.className = "art-status";
    const remote = artPick.items.filter(it => it.source !== "pc" && it.source !== "link").length;
    status.textContent = artPick.web && artPick.web.searching
      ? `Searching ${artEngineName(artPick.web.engine)}…`
      : !artPick.done
      ? "Looking on Steam, SteamGridDB and IGDB…"
      : visible.length === 0 && artPick.items.length
        ? "Nothing matches these filters. X changes them."
        : remote === 0 ? "No pictures were found online for this game. Search the web, or bring your own above." : "";
    if (status.textContent) grid.appendChild(status);

    grid.__shape = shape;
    grid.scrollTop = keep;
    watchOverflow(grid);
  }
  paintArtFocus();
}

function artCell(it, look, cellW, cellH) {
  const cell = document.createElement("div");
  cell.className = "art-cell";
  cell.dataset.focusable = "";
  cell.dataset.focusKey = "art:" + it.id;
  const pic = document.createElement("div");
  pic.className = "art-pic";
  pic.style.height = `${cellH}px`;
  cell.appendChild(pic);
  const cap = document.createElement("div");
  cap.className = "art-cap";
  cell.appendChild(cap);
  const draw = (size) => {
    pic.innerHTML = "";
    if (!size) { pic.classList.add("failed"); pic.innerHTML = `<span>Could not load</span>`; return; }
    const box = artBoxSize(look, size.w / size.h);
    const scale = Math.min(cellW / box.w, cellH / box.h);
    pic.appendChild(artRender(look, artThumbUrl(it), size, scale));
    // A filter by fit needs the size; it is known now.
    if (artPick && artPick.filters.fit !== "any") scheduleArtRender();
  };
  const declared = it.width && it.height ? { w: it.width, h: it.height } : null;
  if (declared) { draw(declared); artMeasure(artThumbUrl(it), () => {}); }
  else artMeasure(artThumbUrl(it), draw);
  const size = declared || artItemSize(it);
  const bits = [];
  const label = it.theme ? `Picked for ${artThemeNameOf(it.theme)}` : it.label;
  if (label && !(it.current && artInUse(it))) bits.push(label);
  if (size && it.width) bits.push(`${it.width}×${it.height}`);
  cap.innerHTML = `${artInUse(it) ? `<span class="art-inuse">✓ In use</span>` : ""}<span>${esc(bits.join(" · ") || "")}</span>`;
  return cell;
}

let artRenderTimer = 0;
function scheduleArtRender() {
  if (artRenderTimer) return;
  artRenderTimer = setTimeout(() => { artRenderTimer = 0; renderArtPicker(); }, 120);
}

/* The highlight, and the big preview of whatever it is on. */
function paintArtFocus() {
  if (!artPick) return;
  const scope = $("overlay-art");
  const keys = Nav.focusables(scope).map(el => Nav.keyOf(el));
  // The highlighted picture filtered away: the first picture left, else the first tile.
  if (!keys.includes(artPick.focus)) {
    const firstArt = keys.find(k => k.startsWith("art:"));
    artPick.focus = (artPick.focus && artPick.focus.startsWith("art:") && firstArt) || keys[0] || null;
  }
  setScopeKey(scope, artPick.focus);
  const cur = focusEl(scope);
  const show = focusVisible();
  Nav.focusables(scope).forEach(el => el.classList.toggle("focused", show && el === cur));
  if (cur && show) revealFocus(cur);
  artPreview(cur);
  const it = artFocusedItem();
  const act = artPick.focus && artPick.focus.startsWith("act:");
  // LB and RB name the tabs they go to.
  const tabs = artPick.tabs, at = Math.max(0, tabs.indexOf(artPick.slot));
  const tabName = (i) => (ART_SLOTS.find(x => x.slot === tabs[(i + tabs.length) % tabs.length]) || {}).name;
  const html = foot(["A", act ? "Choose" : it && artInUse(it) ? "In use" : "Use this"], ["X", "Filter"],
    // Two tabs: both shoulders go to the other one, so the legend names it once.
    ...(tabs.length > 2 ? [["LB", tabName(at - 1)], ["RB", tabName(at + 1)]] : tabs.length === 2 ? [["RB", tabName(at + 1)]] : []), ["B", "Back"]);
  const footEl = $("artFoot");
  if (footEl.__html !== html) { footEl.innerHTML = html; footEl.__html = html; }
}

function artFocusedItem() {
  if (!artPick || !artPick.focus || !artPick.focus.startsWith("art:")) return null;
  const id = parseInt(artPick.focus.slice(4), 10);
  return artPick.items.find(x => x.id === id) || null;
}

/* The preview: the highlighted picture as large as the pane allows, drawn the theme's way, and
   underneath it where it came from, its size, and what the theme will do to it. On one of the
   "add your own" tiles it shows the picture in use now. */
function artPreview(cur) {
  const stage = $("artStage"), cap = $("artCaption");
  const look = artLookNow();
  const g = gameById(artPick.gameId);
  const it = artFocusedItem();
  let url = null, lines = [];
  if (it) {
    url = artItemUrl(it);
    const src = it.source === "store" ? storeSourceName() : it.source === "web" ? artEngineName(it.engine) : (ART_SOURCES.find(s => s.id === it.source) || { name: it.source }).name;
    const head = [src, it.theme ? `picked for ${artThemeNameOf(it.theme)}` : it.label, it.style ? ART_STYLES[it.style] || it.style : null, it.author ? `by ${it.author}` : null].filter(Boolean);
    lines.push(`<div class="art-cap-head">${esc(head.join(" · "))}</div>`);
  } else {
    url = artCurrentFile(g, artPick.slot) ? artUrl(artCurrentFile(g, artPick.slot)) : null;
    const act = artPick.focus ? artPick.focus.slice(4) : "";
    const what = act === "device" ? "Choose a picture file on this PC. It is used as soon as you pick it."
      : act === "link" ? "Type or paste the address of a picture. It shows here first, then A uses it."
      : act === "reset" ? "Go back to the art the launcher fetches. The next scan picks it again."
      : act === "web" ? (artPick.web ? `Search ${artEngineName(artWebEngine)} again with other words.`
        : `Search ${artEngineName(artWebEngine)} for this game, for pictures of this tab's shape only. They show below, drawn the way your theme draws them; X changes the engine and narrows them by fit.`)
      : "";
    lines.push(`<div class="art-cap-head">${url ? "In use now" : "No picture yet"}</div>`);
    if (what) lines.push(`<div class="art-cap-line">${esc(what)}</div>`);
  }
  if (artPick.busy) lines.push(`<div class="art-cap-line">Downloading…</div>`);

  const key = [url, look.slot, look.w, look.h].join("|");
  const draw = (size) => {
    if (!artPick || stage.__key !== key) return;
    stage.innerHTML = "";
    const aspect = size ? size.w / size.h : 0;
    const box = artBoxSize(look, aspect);
    const maxW = stage.clientWidth || 560, maxH = stage.clientHeight || 420;
    const scale = Math.min(maxW / box.w, maxH / box.h, 2);
    stage.appendChild(look.backdrop ? artBackdropRender(size ? url : null, size, scale) : artRender(look, size ? url : null, size, scale));
    const info = [];
    if (size) info.push(`${size.w} × ${size.h} · ${(size.w / size.h).toFixed(2)}:1`);
    const fit = artFitInfo(look, aspect);
    const capLines = lines.slice();
    if (info.length) capLines.push(`<div class="art-cap-line mono">${esc(info.join(""))}</div>`);
    if (fit.text) capLines.push(`<div class="art-cap-fit ${fit.kind}">${esc(fit.text)}</div>`);
    if (look.backdrop) capLines.push(`<div class="art-cap-line">As ${esc(artThemeName())} hangs it behind the library and the game's page, before the trailer starts.</div>`);
    else if (!look.found) capLines.push(`<div class="art-cap-line">${esc(artThemeName())} does not show the ${artSlotWord(look.slot)} in its library. It is drawn here in its own shape, and shows in themes that use it.</div>`);
    // Nova draws a game's icon and only falls back to its box art without one: a box art picked
    // for a game with an icon would change nothing on screen, so the window says what it shows.
    const shown = !look.backdrop && !look.own ? artPick.tabs.find(s => s !== look.slot && artPick.looks[s] && artPick.looks[s].own) : null;
    if (shown) capLines.push(`<div class="art-cap-line">${esc(artThemeName())} shows this game's ${artSlotWord(shown)} instead. Its ${artSlotWord(look.slot)} shows for games without one.</div>`);
    capLines.push(`<div class="art-cap-line">Kept for ${esc(artThemeName())}: other themes keep their own picks.</div>`);
    if (url && !size) capLines.push(`<div class="art-cap-line">That picture could not be loaded here.</div>`);
    cap.innerHTML = capLines.join("");
  };
  if (stage.__key === key) {
    // The picture is up; only the words under it may have changed (busy, a label).
    const size = url ? artPickSizes.get(url) : null;
    if (url && size === undefined) return;
    draw(size && size !== "fail" ? size : null);
    return;
  }
  stage.__key = key;
  if (!url) { draw(null); return; }
  cap.innerHTML = lines.join("");
  artMeasure(url, draw);
}

/* ------------------------------------------------------------------ acting */

function artActivate(key) {
  if (!artPick || !key) return;
  const g = gameById(artPick.gameId);
  if (key === "act:device") { send({ cmd: "pickCover", id: g.id, slot: artPick.slot, theme: artPick.theme }); return; }
  if (key === "act:link") {
    openInput("IMAGE ADDRESS", "", (v) => {
      const url = String(v || "").trim();
      if (!artPick || !url) return;
      if (!/^https?:\/\/\S+$/i.test(url)) { toast("That is not a web address"); return; }
      let it = artPick.items.find(x => x.url === url);
      if (!it) { it = { id: artPick.nextId++, source: "link", url, label: "Your link" }; artPick.items.unshift(it); }
      // Shown, not used: the preview is the point. A uses it from there.
      artPick.filters = { source: "all", fit: "any", style: "any" };
      artPick.focus = "art:" + it.id;
      renderArtPicker(true);
    });
    return;
  }
  if (key === "act:web") {
    const w = artPick.web;
    if (w && w.searching) return;
    if (!w) { send({ cmd: "artWebSearch", id: g.id, slot: artPick.slot, engine: artWebEngine }); return; }
    openInput("SEARCH GOOGLE IMAGES", w.query, (v) => {
      const q = String(v || "").trim();
      if (artPick && q) send({ cmd: "artWebSearch", id: g.id, slot: artPick.slot, query: q, engine: artWebEngine });
    });
    return;
  }
  if (key === "act:reset") {
    send({ cmd: "resetArt", id: g.id, slot: artPick.slot, theme: artPick.theme });
    artPick.applied = null;
    return;
  }
  const it = artPick.items.find(x => "art:" + x.id === key);
  if (!it || artInUse(it) || artPick.busy) return;
  artPick.pending = it.id;
  send({ cmd: "artApply", id: g.id, slot: artPick.slot, theme: artPick.theme, ...(it.file ? { file: it.file } : { url: it.url }) });
}

function artInput(btn) {
  switch (btn) {
    case "Up": case "Down": case "Left": case "Right": {
      if (navMove(btn)) {
        const el = focusEl($("overlay-art"));
        if (el) artPick.focus = Nav.keyOf(el);
      }
      paintArtFocus();
      break;
    }
    case "A": if (focusVisible()) artActivate(artPick.focus); break;
    case "X": openArtFilters(); break;
    case "LB": artSwitchTab(-1); break;
    case "RB": artSwitchTab(1); break;
    case "B": closeArtPicker(); break;
  }
}

// The pointer: resting on a tile makes it the highlight (and the preview), a click uses it.
$("overlay-art").addEventListener("mouseover", (e) => {
  if (!artPick || !hoverEnabled()) return;
  const cell = e.target instanceof Element ? e.target.closest("#artGrid [data-focusable]") : null;
  if (!cell || Nav.keyOf(cell) === artPick.focus) return;
  artPick.focus = Nav.keyOf(cell);
  paintArtFocus();
});
$("overlay-art").addEventListener("click", (e) => {
  if (!artPick || !(e.target instanceof Element)) return;
  const tab = e.target.closest("[data-art-tab]");
  if (tab) { artSetTab(tab.dataset.artTab); return; }
  if (e.target.closest("[data-art-chip]")) { artFilterChoice(e.target.closest("[data-art-chip]").dataset.artChip); return; }
  const cell = e.target.closest("#artGrid [data-focusable]");
  if (cell) { artPick.focus = Nav.keyOf(cell); paintArtFocus(); artActivate(artPick.focus); }
});
