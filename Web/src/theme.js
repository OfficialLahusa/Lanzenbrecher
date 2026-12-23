// The look of the HUD, ported from the client's UI/Theme.cs and ColorPalette.cs: colors, the Open Sans fonts at ImGui's
// sizes, and drawing helpers that draw like the client's ImGui draw lists (rounded panels snapped to pixels, glows, text
// placed as ImGui places it, atlas icons tinted with a color, cards in the client's card style). Coordinates are HUD units:
// the caller scales the canvas by the UI scale, as the client scales ImGui's vertices.

import { tinted, spriteRect, Sprite } from "./atlas.js";

export const rgba = (r, g, b, a = 255) => ({ r, g, b, a });
export const css = (c, alpha = 1) => `rgba(${c.r},${c.g},${c.b},${(c.a / 255) * alpha})`;
export const withAlpha = (c, alpha) => rgba(c.r, c.g, c.b, Math.max(0, Math.min(255, Math.floor(alpha * 255))));
export const lerp = (a, b, t) => {
  t = Math.max(0, Math.min(1, t));
  // Truncated like the client's byte casts
  const mix = (x, y) => Math.trunc(x + (y - x) * t);
  return rgba(mix(a.r, b.r), mix(a.g, b.g), mix(a.b, b.b), mix(a.a, b.a));
};

// Panel colors (Theme.cs)
export const Theme = {
  Background: rgba(8, 25, 76),
  Panel: rgba(15, 33, 86, 250),
  PanelRaised: rgba(26, 44, 99),
  PanelActive: rgba(42, 59, 114),
  Border: rgba(44, 69, 136),
  BorderLight: rgba(68, 96, 159),
  Text: rgba(255, 255, 255),
  TextSoft: rgba(201, 214, 245),
  TextMuted: rgba(159, 176, 216),
  TextFaint: rgba(111, 128, 168),
  Accent: rgba(42, 91, 215),
  AccentBorder: rgba(127, 162, 255),
  Highlight: rgba(255, 226, 122),
  Shadow: rgba(0, 0, 0, 90),
  White: rgba(255, 255, 255),
  Rounding: 14,
};

// ColorPalette.cs
export const Palette = {
  Water: rgba(0x2d, 0x64, 0x9d),
  Lumber: rgba(0x44, 0x92, 0x47),
  Brick: rgba(0xd1, 0x70, 0x40),
  Wool: rgba(0x96, 0xb1, 0x41),
  Grain: rgba(0xe9, 0xbb, 0x4e),
  Ore: rgba(0xa5, 0xaa, 0xa7),
  Desert: rgba(0xd6, 0xcf, 0x9d),
  TileBorder: rgba(0xd5, 0xbe, 0x84),
  DevelopmentPurple: rgba(0x88, 0x49, 0xa0),
  DevelopmentDarkPurple: rgba(0x44, 0x25, 0x50),
  PortBrown: rgba(0x65, 0x35, 0x0f),
};

const PlayerColors = [rgba(0, 0, 255), rgba(255, 0, 0), rgba(0, 255, 0), rgba(255, 165, 0)];
export const playerColor = (seat) => PlayerColors[seat];
// A lighter shade for text on dark panels
export const playerTextColor = (seat) => [rgba(111, 140, 255), rgba(255, 96, 96), rgba(62, 240, 62), rgba(254, 168, 1)][seat] ?? Theme.Text;
// Readable text on a player color
export const textOnPlayer = (seat) => (seat === 0 || seat === 1 ? Theme.Text : rgba(40, 30, 0));
export const playerName = (seat) => ["Blue", "Red", "Green", "Orange"][seat] ?? `Player ${seat}`;

// SFML's color product: each channel times the other's over 255
const modulate = (a, b) => rgba(Math.trunc((a.r * b.r) / 255), Math.trunc((a.g * b.g) / 255), Math.trunc((a.b * b.b) / 255), Math.trunc((a.a * b.a) / 255));

export function tileColor(type) {
  return Palette[type] ?? null;
}

// The darker icon color of a tile or card type (ColorPalette.GetTileIconColor)
export function tileIconColor(type) {
  const color = tileColor(type);
  if (type === "Grain" || type === "Brick") {
    const max = Math.max(color.r, color.g, color.b);
    // As in C#: the factor in float, each channel cast to a byte before the product
    const fac = Math.fround((255 / max) * (type === "Grain" ? 0.8 : 0.7));
    return modulate(color, rgba(Math.trunc(Math.fround(color.r * fac)), Math.trunc(Math.fround(color.g * fac)), Math.trunc(Math.fround(color.b * fac))));
  }
  if (type === "Wool") return rgba(230, 230, 230);
  return modulate(color, rgba(128, 128, 128));
}

export function portIconColor(type) {
  return tileIconColor(type === "Generic" ? "Wool" : type);
}

export const cardColor = (type) => (type === "Unknown" ? Palette.DevelopmentPurple : tileColor(type));
export const cardIconColor = (type) => (type === "Unknown" ? Palette.DevelopmentDarkPurple : tileIconColor(type));

export const ResourceTypes = ["Lumber", "Brick", "Wool", "Grain", "Ore"];
export const DevelopmentTypes = ["Knight", "RoadBuilding", "YearOfPlenty", "Monopoly", "VictoryPoint"];
export const resourceSprite = (type) => Sprite[type === "Unknown" ? "QuestionMark" : type];
export const developmentSprite = (type) =>
  ({ Unknown: Sprite.QuestionMark, Knight: Sprite.Knight, RoadBuilding: Sprite.Road, YearOfPlenty: Sprite.YearOfPlenty, Monopoly: Sprite.Monopoly, VictoryPoint: Sprite.VictoryPoint })[type];

// Fonts: ImGui sizes a font by the height from its ascender to its descender (stbtt_ScaleForPixelHeight), CSS by the em.
// Open Sans has 2048 units per em, an ascender of 2189 and a descender of -600 in every weight.
const UnitsPerEm = 2048, Ascender = 2189, Descender = -600, CapHeight = 1462, XHeight = 1096;
export const Fonts = {
  Regular13: { face: "OS Regular", size: 13 },
  Regular15: { face: "OS Regular", size: 15 },
  Regular17: { face: "OS Regular", size: 17 },
  SemiBold15: { face: "OS SemiBold", size: 15 },
  SemiBold17: { face: "OS SemiBold", size: 17 },
  Bold13: { face: "OS Bold", size: 13 },
  Bold15: { face: "OS Bold", size: 15 },
  Bold17: { face: "OS Bold", size: 17 },
  Bold20: { face: "OS Bold", size: 20 },
  Bold22: { face: "OS Bold", size: 22 },
  ExtraBold36: { face: "OS ExtraBold", size: 36 },
};

export async function loadFonts(base) {
  const files = { "OS Regular": "OpenSans-Regular.ttf", "OS SemiBold": "OpenSans-SemiBold.ttf", "OS Bold": "OpenSans-Bold.ttf", "OS ExtraBold": "OpenSans-ExtraBold.ttf" };
  await Promise.all(Object.entries(files).map(async ([name, file]) => {
    const face = new FontFace(name, `url(${base}/Open_Sans/static/${file})`);
    document.fonts.add(await face.load());
  }));
}

// The UI scale the canvas is drawn at (GUIImpl.UIScale)
export const UI = { scale: 1 };

// .NET's rounding (Math.Round, MathF.Round, Vector2.Round): halves to the even neighbor, so 12.5 is 12 and 13.5 is 14. The
// client rounds its pixel positions so, and at a UI scale of 1.25 halves come up all the time
export function roundEven(v) {
  const r = Math.round(v);
  return r - v === 0.5 && r % 2 !== 0 ? r - 1 : r;
}

function setFont(ctx, font) {
  ctx.font = `${(font.size * UnitsPerEm) / (Ascender - Descender)}px "${font.face}"`;
  ctx.fontKerning = "none";
  ctx.textBaseline = "alphabetic";
  ctx.textAlign = "left";
}

// ImGui's ascent of a font rasterized at its size times the UI scale, in HUD units (rounded up as ImGui rounds it)
const ascent = (font) => Math.floor((Ascender * font.size * UI.scale) / (Ascender - Descender) + 1) / UI.scale;

// ImGui.CalcTextSize: the advances summed, the width rounded as ImGui rounds it, the height the font's size
export function textSize(ctx, font, text) {
  setFont(ctx, font);
  const width = ctx.measureText(text).width;
  return { x: Math.trunc(width + 0.95), y: font.size };
}

// How text reaches the screen: the canvas's own text (supersample 1), or each text drawn that many times larger and scaled
// down once into a bitmap at the screen's resolution, which is cached and laid on the screen's pixel grid. The browser
// hints its glyphs and draws them heavier than the client's ImGui, whose stb_truetype covers each pixel by the glyph's
// exact area; scaled down from four times the size, the glyphs come out the same and as crisp. The cache holds at most
// TextCacheSize bitmaps and pixelBudget pixels (a phone's browser limits the memory of all its canvases together, and a
// phone's bitmaps are large)
export const TextRender = { supersample: 4, pixelBudget: 16_000_000 };
const textCache = new Map();
const TextCacheSize = 2000, TextPad = 3;
// The largest the scratch canvas grows (a phone's browser refuses or blanks canvases past its limits): larger texts are
// drawn plain. And how long the page asks for no new canvas after the browser refused one (in ms)
const LargeWidth = 8192, LargeHeight = 1024, RefusedPause = 2000;
// The canvases text is measured on and drawn on at the larger size, made once; the pixels of all cached bitmaps; when the
// browser last refused a canvas
let measuring = null, large = null, cachedPixels = 0, refusedAt = -Infinity;
// How many new bitmaps the frame may still make and for how long (in ms), and whether it drew a text as plain text for want
// of one
let newLeft = Infinity, timeLeft = Infinity, behind = false;

// A bitmap leaves the cache: its memory is given back at once, since a phone's browser counts a canvas until it is
// collected otherwise
function release(canvas) {
  cachedPixels -= canvas.width * canvas.height;
  canvas.width = 0;
  canvas.height = 0;
}

// A frame starts: it may make that many new bitmaps (making one costs a few hundred times drawing it, and a resized window or
// a dialog that opens needs many) and begins none once they took that long, which a slow phone reaches first. The texts beyond
// are drawn as plain text and later frames make theirs, at least one each
export function beginTextFrame(newBitmaps = Infinity, ms = Infinity) {
  newLeft = newBitmaps;
  timeLeft = ms;
  behind = false;
}

// Whether the last frame drew a text as plain text that a later frame will make a bitmap for
export const textBehind = () => behind;

export const textCacheStats = () => ({ entries: textCache.size, pixels: cachedPixels });

export function clearTextCache() {
  for (const canvas of textCache.values()) release(canvas);
  textCache.clear();
  cachedPixels = 0;
  measuring = large = null;
  refusedAt = -Infinity;
}

// A text's bitmap at a device scale with its start at a fraction of a pixel (the bitmap goes onto whole pixels), or null
// where the frame may make no more, the text is too large or the browser gives no canvas (a while after it refused one)
function textBitmap(font, color, text, k, fx, fy) {
  const s = TextRender.supersample;
  const key = `${font.face}|${font.size}|${k}|${UI.scale}|${color.r},${color.g},${color.b},${color.a}|${fx}|${fy}|${text}`;
  const hit = textCache.get(key);
  if (hit) {
    // The most recently used last, so the oldest go first when the cache is full
    textCache.delete(key);
    textCache.set(key, hit);
    return hit;
  }
  // After a refusal the browser is out of canvas memory: plain text a while, which no later frame waits for
  if (performance.now() - refusedAt < RefusedPause) return null;
  if (newLeft <= 0 || timeLeft <= 0) {
    behind = true;
    return null;
  }
  const begun = performance.now();
  const refused = () => {
    refusedAt = performance.now();
    return null;
  };
  measuring ??= document.createElement("canvas");
  large ??= document.createElement("canvas");
  const measure = measuring.getContext("2d"), g = large.getContext("2d");
  if (!measure || !g) return refused();
  setFont(measure, font);
  const width = Math.ceil(measure.measureText(text).width * k) + 2 * TextPad + 1;
  const height = Math.ceil(font.size * 1.5 * k) + 2 * TextPad + 1;
  if (width * s > LargeWidth || height * s > LargeHeight) return null;
  // Drawn at s times the size into the large canvas's corner, cleared first, the start at the same fraction of a pixel.
  // The large canvas only grows (a new size clears it and resets its state)
  if (large.width < width * s) large.width = width * s;
  if (large.height < height * s) large.height = height * s;
  g.setTransform(1, 0, 0, 1, 0, 0);
  g.clearRect(0, 0, width * s, height * s);
  g.setTransform(k * s, 0, 0, k * s, (TextPad + fx) * s, (TextPad + fy) * s);
  setFont(g, font);
  g.fillStyle = css(color);
  g.fillText(text, 0, ascent(font));
  const bitmap = document.createElement("canvas");
  bitmap.width = width;
  bitmap.height = height;
  const b = bitmap.getContext("2d");
  if (!b) return refused();
  b.imageSmoothingEnabled = true;
  b.imageSmoothingQuality = "high";
  b.drawImage(large, 0, 0, width * s, height * s, 0, 0, width, height);
  newLeft--;
  timeLeft -= performance.now() - begun;
  // Room for it: the least recently used go first, until the cache is within its count and its pixels
  const area = width * height;
  for (const [old, canvas] of textCache) {
    if (textCache.size < TextCacheSize && cachedPixels + area <= TextRender.pixelBudget) break;
    textCache.delete(old);
    release(canvas);
  }
  textCache.set(key, bitmap);
  cachedPixels += area;
  return bitmap;
}

// ImDrawList.AddText: the start floored to whole units, the baseline at the font's ascent
export function drawText(ctx, font, x, y, color, text) {
  if (!text) return;
  if (TextRender.supersample > 1 && typeof document !== "undefined") {
    // Where the text starts on the screen, in device pixels, through the canvas's scale
    const m = ctx.getTransform();
    const px = m.a * Math.floor(x) + m.e, py = m.d * Math.floor(y) + m.f;
    const ix = Math.floor(px), iy = Math.floor(py);
    const fx = Math.round((px - ix) * 8) / 8, fy = Math.round((py - iy) * 8) / 8;
    const bitmap = textBitmap(font, color, text, m.a, fx, fy);
    if (bitmap) {
      ctx.save();
      ctx.setTransform(1, 0, 0, 1, 0, 0);
      ctx.drawImage(bitmap, ix - TextPad, iy - TextPad);
      ctx.restore();
      return;
    }
  }
  setFont(ctx, font);
  ctx.fillStyle = css(color);
  ctx.fillText(text, Math.floor(x), Math.floor(y) + ascent(font));
}

// The baseline that makes a line of text look centered on a height around cy (Theme.OpticalBaseline): the middle between
// its capitals' center and its lowercase letters' center lies there. Centering the line's box, as ImGui's layout does,
// leaves Open Sans's capitals high and its lowercase low in a pill
export const opticalBaseline = (font, cy) => cy + ((CapHeight + XHeight) * font.size) / (Ascender - Descender) / 4;

// Where to draw a line of text (drawText's top) so its baseline lies at a height (Theme.TopForBaseline)
export const topForBaseline = (font, baseline) => baseline - ascent(font);

export function textCentered(ctx, font, cx, cy, color, text) {
  const size = textSize(ctx, font, text);
  drawText(ctx, font, cx - size.x / 2, cy - size.y / 2, color, text);
}

export function textRight(ctx, font, right, top, color, text) {
  const size = textSize(ctx, font, text);
  drawText(ctx, font, right - size.x, top, color, text);
}

// A rect in HUD units moved to the nearest whole pixels of the scaled screen (Theme.SnapToPixels)
function snap(min, max) {
  const s = UI.scale;
  const r = (v) => roundEven(v * s) / s;
  return [{ x: r(min.x), y: r(min.y) }, { x: r(max.x), y: r(max.y) }];
}

// ImDrawList.PathRect's clamping of the radius, then the path of a rounded rect
function roundRectPath(ctx, a, b, rounding, corners = { tl: true, tr: true, br: true, bl: true }) {
  const top = corners.tl && corners.tr, bottom = corners.bl && corners.br, left = corners.tl && corners.bl, right = corners.tr && corners.br;
  rounding = Math.min(rounding, Math.abs(b.x - a.x) * (top || bottom ? 0.5 : 1) - 1);
  rounding = Math.min(rounding, Math.abs(b.y - a.y) * (left || right ? 0.5 : 1) - 1);
  ctx.beginPath();
  if (rounding <= 0) {
    ctx.rect(a.x, a.y, b.x - a.x, b.y - a.y);
    return;
  }
  const tl = corners.tl ? rounding : 0, tr = corners.tr ? rounding : 0, br = corners.br ? rounding : 0, bl = corners.bl ? rounding : 0;
  ctx.moveTo(a.x, a.y + tl);
  if (tl > 0) ctx.arc(a.x + tl, a.y + tl, tl, Math.PI, 1.5 * Math.PI);
  ctx.lineTo(b.x - tr, a.y);
  if (tr > 0) ctx.arc(b.x - tr, a.y + tr, tr, 1.5 * Math.PI, 2 * Math.PI);
  ctx.lineTo(b.x, b.y - br);
  if (br > 0) ctx.arc(b.x - br, b.y - br, br, 0, 0.5 * Math.PI);
  ctx.lineTo(a.x + bl, b.y);
  if (bl > 0) ctx.arc(a.x + bl, b.y - bl, bl, 0.5 * Math.PI, Math.PI);
  ctx.closePath();
}

export const Corners = {
  All: { tl: true, tr: true, br: true, bl: true },
  Top: { tl: true, tr: true, br: false, bl: false },
};

export function roundRectFilled(ctx, min, max, color, rounding = 0, corners = Corners.All) {
  [min, max] = snap(min, max);
  if (rounding <= 0) {
    ctx.fillStyle = css(color);
    ctx.fillRect(min.x, min.y, max.x - min.x, max.y - min.y);
    return;
  }
  roundRectPath(ctx, min, max, rounding, corners);
  ctx.fillStyle = css(color);
  ctx.fill();
}

// An outline over whole pixels: snapped, as many pixels thick as the scaled thickness rounds to
export function roundRect(ctx, min, max, color, rounding = 0, thickness = 1) {
  [min, max] = snap(min, max);
  const pixels = Math.max(1, roundEven(thickness * UI.scale));
  thickness = pixels / UI.scale;
  const h = thickness / 2;
  const a = { x: min.x + h, y: min.y + h }, b = { x: max.x - h, y: max.y - h };
  if (rounding <= 0) {
    ctx.beginPath();
    ctx.rect(a.x, a.y, b.x - a.x, b.y - a.y);
  } else roundRectPath(ctx, a, b, rounding);
  ctx.strokeStyle = css(color);
  ctx.lineWidth = thickness;
  ctx.stroke();
}

// A rounded panel with a soft shadow and a border (Theme.DrawPanel)
export function drawPanel(ctx, min, max, border = Theme.Border, rounding = Theme.Rounding, fill = Theme.Panel, borderWidth = 1) {
  roundRectFilled(ctx, { x: min.x, y: min.y + 4 }, { x: max.x, y: max.y + 6 }, Theme.Shadow, rounding);
  roundRectFilled(ctx, min, max, fill ?? Theme.Panel, rounding);
  roundRect(ctx, min, max, border ?? Theme.Border, rounding, borderWidth);
}

// A glow fading out over 10 units in one-pixel rings (Theme.Glow)
export function glow(ctx, min, max, color, rounding = Theme.Rounding, strength = 1) {
  const pixel = 1 / UI.scale;
  const rings = Math.max(1, roundEven(10 * UI.scale));
  for (let i = 0; i < rings; i++) {
    const fade = 1 - (i + 0.5) / rings;
    const grow = (i + 1) * pixel;
    roundRect(ctx, { x: min.x - grow, y: min.y - grow }, { x: max.x + grow, y: max.y + grow }, withAlpha(color, 0.3 * strength * fade * fade), rounding + grow, pixel);
  }
}

export function circleFilled(ctx, cx, cy, r, color) {
  ctx.beginPath();
  ctx.arc(cx, cy, r, 0, 2 * Math.PI);
  ctx.fillStyle = css(color);
  ctx.fill();
}

// ImDrawList.AddCircle: the stroke centered on the radius
export function circle(ctx, cx, cy, r, color, thickness) {
  ctx.beginPath();
  ctx.arc(cx, cy, r, 0, 2 * Math.PI);
  ctx.strokeStyle = css(color);
  ctx.lineWidth = thickness;
  ctx.stroke();
}

// An open arc from one angle to another (radians, clockwise from the right, as ImGui's PathArcTo and PathStroke)
export function arc(ctx, cx, cy, r, start, end, color, thickness) {
  ctx.beginPath();
  ctx.arc(cx, cy, r, start, end);
  ctx.strokeStyle = css(color);
  ctx.lineWidth = thickness;
  ctx.lineCap = "butt";
  ctx.stroke();
}

export function line(ctx, ax, ay, bx, by, color, thickness = 1) {
  ctx.beginPath();
  ctx.moveTo(ax, ay);
  ctx.lineTo(bx, by);
  ctx.strokeStyle = css(color);
  ctx.lineWidth = thickness;
  ctx.lineCap = "butt";
  ctx.stroke();
}

// An atlas sprite tinted with a color (Theme.Icon): the cell pulled in by about a texel of the level in use, as the client
// pulls its UVs in so mipmaps don't blend the neighboring cell into the border
export function icon(ctx, sprite, min, max, tint) {
  if (tint.a === 0) return;
  const rect = spriteRect(sprite);
  const pixels = Math.max(1, (max.x - min.x) * UI.scale);
  const inset = Math.max(0, Math.min(rect.w / pixels, rect.w / 16));
  const shrinkX = (max.x - min.x) * (inset / rect.w), shrinkY = (max.y - min.y) * (inset / rect.h);
  const image = tinted(sprite, tint);
  ctx.save();
  ctx.globalAlpha = tint.a / 255;
  ctx.imageSmoothingEnabled = true;
  ctx.imageSmoothingQuality = "high";
  ctx.drawImage(image, inset, inset, rect.w - 2 * inset, rect.h - 2 * inset, min.x + shrinkX, min.y + shrinkY, max.x - min.x - 2 * shrinkX, max.y - min.y - 2 * shrinkY);
  ctx.restore();
}

// The buy button's icon, and the robber on the board and where it could go
export const BuyIcon = rgba(200, 160, 230), RobberColor = rgba(0, 0, 0), RobberGhost = rgba(25, 25, 25);

// Every sprite and color a game shows. Tinting one takes a slow phone about 20 ms, which made the frame late that showed it
// first (a dialog's took 60 ms together), so the page tints them ahead in its spare time
export function gameIcons() {
  const players = PlayerColors.flatMap((color) => [Sprite.Road, Sprite.Settlement, Sprite.City].map((sprite) => [sprite, color]));
  const development = [false, true].flatMap((muted) => ["Unknown", ...DevelopmentTypes].map((type) => [developmentSprite(type), developmentIconColor(muted)]));
  const dice = [Sprite.DiceOne, Sprite.DiceTwo, Sprite.DiceThree, Sprite.DiceFour, Sprite.DiceFive, Sprite.DiceSix].map((sprite) => [sprite, Theme.White]);
  return [
    ...ResourceTypes.map((type) => [resourceSprite(type), cardIconColor(type)]), [Sprite.Desert, tileIconColor("Desert")],
    [Sprite.Port, Palette.PortBrown], [Sprite.QuestionMark, portIconColor("Generic")], [Sprite.Robber, RobberColor], [Sprite.Robber, RobberGhost],
    [Sprite.Development, Palette.DevelopmentDarkPurple], [Sprite.Development, BuyIcon],
    ...[Theme.TextSoft, Theme.Highlight].flatMap((color) => [[Sprite.Knight, color], [Sprite.Road, color]]),
    ...dice, ...players, ...development,
  ];
}

export function iconCentered(ctx, sprite, cx, cy, size, tint) {
  icon(ctx, sprite, { x: cx - size / 2, y: cy - size / 2 }, { x: cx + size / 2, y: cy + size / 2 }, tint);
}

// A card in the client's card style: border and icon in the darker icon color, fill in the card color
export function card(ctx, fill, iconColor, sprite, min, size, withIcon = true, alpha = 1) {
  const border = Math.max(1.5, (size.x * 6) / 80);
  roundRectFilled(ctx, min, { x: min.x + size.x, y: min.y + size.y }, withAlpha(iconColor, alpha), Math.min(2, border));
  roundRectFilled(ctx, { x: min.x + border, y: min.y + border }, { x: min.x + size.x - border, y: min.y + size.y - border }, withAlpha(fill, alpha));
  if (withIcon) iconCentered(ctx, sprite, min.x + size.x / 2, min.y + size.y / 2, size.x * 0.75, withAlpha(iconColor, alpha));
}

export function resourceCard(ctx, type, min, size, withIcon = true, alpha = 1) {
  card(ctx, cardColor(type), cardIconColor(type), resourceSprite(type), min, size, withIcon, alpha);
}

const developmentIconColor = (muted) => (muted ? lerp(Palette.DevelopmentDarkPurple, Theme.Panel, 0.2) : Palette.DevelopmentDarkPurple);

// A development card; muted ones (not playable yet) faded toward the panel but opaque
export function developmentCard(ctx, type, min, size, withIcon = true, alpha = 1, muted = false) {
  const fill = muted ? lerp(Palette.DevelopmentPurple, Theme.Panel, 0.45) : Palette.DevelopmentPurple;
  card(ctx, fill, developmentIconColor(muted), developmentSprite(type), min, size, withIcon, alpha);
}

export function cardBack(ctx, min, size, alpha = 1) {
  const border = Math.max(1.5, (size.x * 6) / 80);
  roundRectFilled(ctx, min, { x: min.x + size.x, y: min.y + size.y }, withAlpha(rgba(201, 214, 245), alpha), 2);
  roundRectFilled(ctx, { x: min.x + border, y: min.y + border }, { x: min.x + size.x - border, y: min.y + size.y - border }, withAlpha(rgba(62, 98, 173), alpha));
}

export function unknownCard(ctx, min, size, alpha = 1) {
  cardBack(ctx, min, size, alpha);
  textCentered(ctx, Fonts.Bold13, min.x + size.x / 2, min.y + size.y / 2, withAlpha(Theme.Text, alpha), "?");
}

// Small cards of a cost side by side, centered on a point
export function costRow(ctx, cost, cx, cy, cardWidth = 15, alpha = 1) {
  const gap = 2;
  const width = cost.length * cardWidth + (cost.length - 1) * gap;
  const size = { x: cardWidth, y: (cardWidth * 4) / 3 };
  let x = cx - width / 2;
  for (const type of cost) {
    resourceCard(ctx, type, { x, y: cy - size.y / 2 }, size, true, alpha);
    x += cardWidth + gap;
  }
}

export function pill(ctx, min, max, fill, font, textColor, text, border = null) {
  const r = (max.y - min.y) / 2;
  roundRectFilled(ctx, min, max, fill, r);
  if (border) roundRect(ctx, min, max, border, r, 2);
  textCentered(ctx, font, (min.x + max.x) / 2, (min.y + max.y) / 2, textColor, text);
}
