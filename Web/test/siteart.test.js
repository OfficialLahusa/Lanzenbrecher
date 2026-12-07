// The landing page's art, as tools/make_icons.py writes it (Website/img): the board behind the header, the emblem above the
// name and beside it on the legal pages, and the picture a shared link shows, each where the pages say and of the size they
// need. Run with: npm test (in Web/)
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const website = fileURLToPath(new URL("../../Website/", import.meta.url));
const page = (name) => readFileSync(join(website, name), "utf8");

// A WebP's width and height: a lossy one's from its frame header, an extended one's from its canvas
function webpSize(bytes) {
  assert.equal(bytes.toString("latin1", 0, 4), "RIFF");
  assert.equal(bytes.toString("latin1", 8, 12), "WEBP");
  const chunk = bytes.toString("latin1", 12, 16);
  if (chunk === "VP8 ") return [bytes.readUInt16LE(26) & 0x3fff, bytes.readUInt16LE(28) & 0x3fff];
  if (chunk === "VP8X") return [1 + bytes.readUIntLE(24, 3), 1 + bytes.readUIntLE(27, 3)];
  if (chunk === "VP8L") { const b = bytes.readUInt32LE(21); return [1 + (b & 0x3fff), 1 + ((b >> 14) & 0x3fff)]; }
  throw new Error(`unknown WebP chunk ${chunk}`);
}

// A JPEG's width and height, from its first frame header (SOF0 to SOF15, but DHT, JPG and DAC)
function jpegSize(bytes) {
  assert.equal(bytes.readUInt16BE(0), 0xffd8);
  for (let at = 2; at < bytes.length; at += 2 + bytes.readUInt16BE(at + 2)) {
    const marker = bytes[at + 1];
    if (marker >= 0xc0 && marker <= 0xcf && ![0xc4, 0xc8, 0xcc].includes(marker)) return [bytes.readUInt16BE(at + 7), bytes.readUInt16BE(at + 5)];
  }
  throw new Error("no frame header");
}

const pngSize = (bytes) => [bytes.readUInt32BE(16), bytes.readUInt32BE(20)];
const meta = (html, property) => html.match(new RegExp(`<meta (?:property|name)="${property}" content="([^"]*)">`))?.[1];

test("the header draws the board behind it, on wide screens and phones alike, large enough for a wide screen", () => {
  const html = page("index.html");
  const pictures = [...html.matchAll(/url\(([^)]+)\)/g)].map((m) => m[1]).filter((url) => url.startsWith("img/"));
  // The header's background and the phone's darker one, the only pictures the styles name
  assert.deepEqual(pictures, ["img/board.webp", "img/board.webp"]);
  const [width, height] = webpSize(readFileSync(join(website, "img", "board.webp")));
  assert.ok(width >= 2400 && height >= 1000, `${width}x${height}`);
});

test("the emblem stands above the name and beside it on the legal pages, drawn at three times its largest size", () => {
  assert.match(page("index.html"), /<header class="hero">\s*<img class="emblem" src="img\/emblem.png" width="160" height="160" alt="">\s*<h1>Lanzenbrecher<\/h1>/);
  for (const legal of ["impressum.html", "datenschutz.html", "nutzungsbedingungen.html", "privacy.html", "terms.html"]) {
    assert.match(page(legal), /<a class="brand" href="\/"><img src="img\/emblem.png" width="40" height="40" alt="">Lanzenbrecher<\/a>/, legal);
  }
  const [width, height] = pngSize(readFileSync(join(website, "img", "emblem.png")));
  assert.equal(width, height);
  assert.ok(width >= 3 * 160, `${width}`);
});

test("a shared link shows the share picture, which is on the site and has the size its tags name", () => {
  const html = page("index.html");
  assert.equal(meta(html, "og:image"), "https://lanzenbrecher.de/img/og.jpg");
  assert.equal(meta(html, "twitter:card"), "summary_large_image");
  const size = jpegSize(readFileSync(join(website, "img", "og.jpg")));
  assert.deepEqual(size, [Number(meta(html, "og:image:width")), Number(meta(html, "og:image:height"))]);
  // The size the link previews ask for
  assert.deepEqual(size, [1200, 630]);
});
