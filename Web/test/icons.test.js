// The project's icon on the game's page (Web/) and on the landing page (Website/), as tools/make_icons.py writes it: every
// page links the same three files, each link names the size its file really has, and the files are where the links point.
// Run with: npm test (in Web/)
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../../", import.meta.url));
// The icons by file name and side in pixels, as make_icons.py's PAGE_ICONS
const Icons = { "icon-32.png": 32, "icon-192.png": 192, "apple-touch-icon.png": 180 };

// A PNG's width and height, from its header (the IHDR chunk right after the signature)
function pngSize(path) {
  const bytes = readFileSync(path);
  assert.equal(bytes.toString("latin1", 1, 4), "PNG", path);
  assert.equal(bytes.toString("latin1", 12, 16), "IHDR", path);
  return [bytes.readUInt32BE(16), bytes.readUInt32BE(20)];
}

// The icon links of a page: rel, sizes (null without) and href, in their order
function iconLinks(html) {
  return [...html.matchAll(/<link\s[^>]*>/g)].map((m) => m[0]).filter((tag) => /rel="(icon|apple-touch-icon)"/.test(tag))
    .map((tag) => ({ rel: tag.match(/rel="([^"]+)"/)[1], sizes: tag.match(/sizes="([^"]+)"/)?.[1] ?? null, href: tag.match(/href="([^"]+)"/)[1] }));
}

const pages = [join(root, "Web", "index.html"), ...readdirSync(join(root, "Website")).filter((f) => f.endsWith(".html")).map((f) => join(root, "Website", f))];

test("every page links the favicon, the large icon and the home screen's icon, each by its real size", () => {
  for (const page of pages) {
    const links = iconLinks(readFileSync(page, "utf8"));
    assert.deepEqual(links, [
      { rel: "icon", sizes: "32x32", href: "icons/icon-32.png" },
      { rel: "icon", sizes: "192x192", href: "icons/icon-192.png" },
      { rel: "apple-touch-icon", sizes: "180x180", href: "icons/apple-touch-icon.png" },
    ], page);
  }
});

test("the icons are next to each page, square and of the sizes the links name", () => {
  for (const folder of ["Web", "Website"]) {
    for (const [name, side] of Object.entries(Icons)) {
      assert.deepEqual(pngSize(join(root, folder, "icons", name)), [side, side], `${folder}/icons/${name}`);
    }
  }
});

test("the game's page and the landing page carry the same icons", () => {
  for (const name of Object.keys(Icons)) {
    assert.deepEqual(readFileSync(join(root, "Web", "icons", name)), readFileSync(join(root, "Website", "icons", name)), name);
  }
});
