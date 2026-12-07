// How the page's text reaches the screen (theme.js): each text drawn larger and scaled down once into a cached bitmap, the
// cache held under a budget of pixels, one scratch canvas for the large drawing, a frame making only so many new bitmaps
// (the rest drawn as plain text until later frames catch up), and plain text where the browser refuses a canvas.
import { test, beforeEach } from "node:test";
import assert from "node:assert/strict";
import { drawText, beginTextFrame, textBehind, textCacheStats, clearTextCache, TextRender, Fonts, rgba } from "../src/theme.js";

// A canvas context that records what is drawn on it, with text 7 units wide a character
function fakeContext(canvas) {
  const calls = [];
  let transform = { a: 1, b: 0, c: 0, d: 1, e: 0, f: 0 };
  return {
    canvas, calls,
    font: "", fontKerning: "", textBaseline: "", textAlign: "", fillStyle: "", imageSmoothingEnabled: false, imageSmoothingQuality: "",
    measureText: (text) => ({ width: text.length * 7 }),
    getTransform: () => transform,
    setTransform(a, b, c, d, e, f) { transform = { a, b, c, d, e, f }; calls.push(["setTransform", a, b, c, d, e, f]); },
    save() {}, restore() {},
    clearRect: (...args) => calls.push(["clearRect", ...args]),
    fillText: (text, x, y) => calls.push(["fillText", text, x, y]),
    drawImage: (...args) => calls.push(["drawImage", ...args]),
  };
}

// A document whose canvases are recorded in the order made; refuse: getContext gives null, as a browser out of canvas memory
function fakeDocument({ refuse = false } = {}) {
  const canvases = [];
  return {
    canvases,
    createElement(kind) {
      assert.equal(kind, "canvas");
      const canvas = { width: 300, height: 150 };
      const ctx = fakeContext(canvas);
      canvas.getContext = () => (refuse ? null : ctx);
      canvas.ctx = ctx;
      canvases.push(canvas);
      return canvas;
    },
  };
}

const White = rgba(255, 255, 255);
const count = (ctx, name) => ctx.calls.filter((c) => c[0] === name).length;
// The bitmaps made so far: the canvases a large drawing was scaled down into
const bitmaps = (doc) => doc.canvases.filter((c) => c.ctx.calls.some((call) => call[0] === "drawImage"));

let doc, screen;
beforeEach(() => {
  doc = fakeDocument();
  globalThis.document = doc;
  TextRender.supersample = 4;
  TextRender.pixelBudget = 16_000_000;
  clearTextCache();
  beginTextFrame();
  screen = fakeContext({ width: 1920, height: 1080 });
});

test("a frame makes at most its budget of new bitmaps, draws the rest as plain text and says so, and the next frame catches up", () => {
  beginTextFrame(2);
  for (const text of ["Blue", "Red", "Green"]) drawText(screen, Fonts.Regular15, 10, 10, White, text);
  assert.equal(count(screen, "drawImage"), 2);
  assert.deepEqual(screen.calls.filter((c) => c[0] === "fillText").map((c) => c[1]), ["Green"]);
  assert.equal(textBehind(), true);

  screen.calls.length = 0;
  beginTextFrame(2);
  for (const text of ["Blue", "Red", "Green"]) drawText(screen, Fonts.Regular15, 10, 10, White, text);
  assert.equal(count(screen, "drawImage"), 3);
  assert.equal(count(screen, "fillText"), 0);
  assert.equal(textBehind(), false);
});

test("texts already cached don't count against a frame's budget", () => {
  for (const text of ["Blue", "Red", "Green"]) drawText(screen, Fonts.Regular15, 10, 10, White, text);
  screen.calls.length = 0;
  beginTextFrame(0);
  for (const text of ["Blue", "Red", "Green"]) drawText(screen, Fonts.Regular15, 10, 10, White, text);
  assert.equal(count(screen, "drawImage"), 3);
  assert.equal(count(screen, "fillText"), 0);
  assert.equal(textBehind(), false);
});

test("without a budget (the comparison harness draws so) every text becomes a bitmap", () => {
  beginTextFrame();
  for (let i = 0; i < 300; i++) drawText(screen, Fonts.Regular15, 10, 10, White, `line ${i}`);
  assert.equal(count(screen, "drawImage"), 300);
  assert.equal(count(screen, "fillText"), 0);
  assert.equal(textBehind(), false);
});

test("the cache holds at most 2000 bitmaps, however small", () => {
  for (let i = 0; i < 2100; i++) drawText(screen, Fonts.Regular15, 10, 10, White, `${i}`);
  assert.equal(textCacheStats().entries, 2000);
  // The first hundred went, the newest are still there
  const made = bitmaps(doc).length;
  drawText(screen, Fonts.Regular15, 10, 10, White, "2099");
  drawText(screen, Fonts.Regular15, 10, 10, White, "100");
  assert.equal(bitmaps(doc).length, made);
  drawText(screen, Fonts.Regular15, 10, 10, White, "99");
  assert.equal(bitmaps(doc).length, made + 1);
});

test("the cache stays under its budget of pixels, the least recently used going first, and counts its pixels right", () => {
  drawText(screen, Fonts.Regular15, 10, 10, White, "aaaa");
  const area = bitmaps(doc)[0].width * bitmaps(doc)[0].height;
  assert.deepEqual(textCacheStats(), { entries: 1, pixels: area });
  // Room for three texts of this size
  TextRender.pixelBudget = 3 * area + 10;
  for (const text of ["bbbb", "cccc", "dddd", "eeee"]) drawText(screen, Fonts.Regular15, 10, 10, White, text);
  assert.deepEqual(textCacheStats(), { entries: 3, pixels: 3 * area });
  // The oldest went: aaaa is made again (and pushes out bbbb), eeee is still there
  const made = bitmaps(doc).length;
  drawText(screen, Fonts.Regular15, 10, 10, White, "eeee");
  assert.equal(bitmaps(doc).length, made);
  drawText(screen, Fonts.Regular15, 10, 10, White, "aaaa");
  assert.equal(bitmaps(doc).length, made + 1);
  assert.deepEqual(textCacheStats(), { entries: 3, pixels: 3 * area });
  // A text used again is the newest: the cache holds dddd, eeee, aaaa from the oldest, dddd used again leaves eeee the
  // oldest, so ffff pushes out eeee and dddd stays
  drawText(screen, Fonts.Regular15, 10, 10, White, "dddd");
  drawText(screen, Fonts.Regular15, 10, 10, White, "ffff");
  const before = bitmaps(doc).length;
  drawText(screen, Fonts.Regular15, 10, 10, White, "dddd");
  assert.equal(bitmaps(doc).length, before, "dddd was used again and stays");
  drawText(screen, Fonts.Regular15, 10, 10, White, "eeee");
  assert.equal(bitmaps(doc).length, before + 1, "eeee went first");
  clearTextCache();
  assert.deepEqual(textCacheStats(), { entries: 0, pixels: 0 });
});

test("the large drawing reuses one scratch canvas, cleared where it draws, so each new text makes only its bitmap", () => {
  drawText(screen, Fonts.Regular15, 10, 10, White, "warm up");
  const canvases = doc.canvases.length;
  for (const text of ["Blue", "Red has a long name", "Green"]) drawText(screen, Fonts.Regular15, 10, 10, White, text);
  assert.equal(doc.canvases.length, canvases + 3);
  // The scratch canvas: the one the texts were drawn on at four times the size, every one after a clearing that covers it
  const large = doc.canvases.filter((c) => c.ctx.calls.some((call) => call[0] === "fillText"));
  assert.equal(large.length, 1);
  const calls = large[0].ctx.calls;
  const texts = calls.map((c, i) => [c, i]).filter(([c]) => c[0] === "fillText");
  assert.equal(texts.length, 4);
  for (const [, i] of texts) {
    const clear = calls.slice(0, i).reverse().find((c) => c[0] === "clearRect" || c[0] === "fillText");
    assert.ok(clear && clear[0] === "clearRect", "cleared before each text");
  }
  // Each bitmap is scaled down from the part of the scratch canvas its text was drawn in: four times its own size
  for (const bitmap of bitmaps(doc)) {
    const draw = bitmap.ctx.calls.find((c) => c[0] === "drawImage");
    assert.deepEqual(draw.slice(2, 10), [0, 0, bitmap.width * 4, bitmap.height * 4, 0, 0, bitmap.width, bitmap.height]);
    const clear = calls.find((c) => c[0] === "clearRect" && c[3] >= bitmap.width * 4 && c[4] >= bitmap.height * 4);
    assert.ok(clear, "a clearing covers the part each bitmap takes");
  }
});

test("where the browser refuses a canvas the text is drawn as plain text, without an error", () => {
  globalThis.document = fakeDocument({ refuse: true });
  clearTextCache();
  assert.doesNotThrow(() => drawText(screen, Fonts.Regular15, 10, 10, White, "Blue"));
  assert.deepEqual(screen.calls.filter((c) => c[0] === "fillText").map((c) => c[1]), ["Blue"]);
  assert.deepEqual(textCacheStats(), { entries: 0, pixels: 0 });
});
