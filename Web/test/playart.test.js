// The landing page's art on the game's own pages: the server hands out Website/img's board and emblem under /img
// (Simulation.csproj), the rooms' screens draw the board behind them and the emblem by their name (rooms.js, by the paths
// roomArt gives), and the admins' page does the same. Run with: npm test (in Web/)
import { test } from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { roomArt } from "../src/roomlogic.js";

const file = (path) => fileURLToPath(new URL(path, import.meta.url));
const text = (path) => readFileSync(file(path), "utf8");
const pngSize = (bytes) => [bytes.readUInt32BE(16), bytes.readUInt32BE(20)];

test("the server hands out the landing page's own board and emblem under /img, where roomArt looks for them", () => {
  const project = text("../../Simulation/Simulation.csproj");
  const links = [...project.matchAll(/<None Include="([^"]*)"\s+Link="wwwroot\\img\\([^"]*)"/g)];
  assert.equal(links.length, 1, "one item for the pictures");
  const [, include, link] = links[0];
  assert.equal(link, "%(Filename)%(Extension)");
  const sources = include.split(";");
  assert.deepEqual(sources, ["..\\Website\\img\\board.webp", "..\\Website\\img\\emblem.png"]);
  for (const source of sources) assert.ok(existsSync(file(`../../Simulation/${source.replaceAll("\\", "/")}`)), source);
  // What the rooms ask for is what the project copies there
  const served = sources.map((s) => `/img/${s.split("\\").pop()}`);
  assert.deepEqual(Object.values(roomArt(false)).sort(), served.sort());
});

test("the rooms' screens draw the board behind them and the emblem by their name, by roomArt's paths", () => {
  const rooms = text("../src/rooms.js");
  // The layer of every screen around the game: the board under a veil, from the variable the start sets
  const layer = rooms.match(/^\.rooms \{[^}]*\}/m)?.[0] ?? "";
  assert.match(layer, /background: [^;]*var\(--board\)/);
  assert.match(rooms, /setProperty\("--board", `url\("\$\{ctx\.art\.board\}"\)`\)/);
  assert.match(rooms, /ctx\.art = roomArt\(Boolean\(discord\)\)/);
  assert.match(rooms, /img\.src = ctx\.art\.emblem/);
  // The start page's emblem above the name, the other screens' beside it, both under the emblem's drawn size of 480
  const [width] = pngSize(readFileSync(file("../../Website/img/emblem.png")));
  for (const size of [...rooms.matchAll(/emblem\(ctx, (\d+)/g)].map((m) => Number(m[1]))) assert.ok(size * 3 <= width, `${size}`);
  assert.match(rooms, /el\("h1", null, "Lanzenbrecher"\)/);
  assert.match(rooms, /emblem\(ctx, 96, "emblem"\),\s*el\("h1", null, "Lanzenbrecher"\)/);
  // No screen names the brand without its emblem any more
  assert.doesNotMatch(rooms, /el\("div", "brand( center)?", "Lanzenbrecher"\)/);
});

test("the admins' page draws the same board under its rooms and the emblem by its title", () => {
  const admin = text("../admin.html");
  // A layer held still behind the page, not the body's own background (fixed there, it paints in seams and iPhones ignore it)
  const layer = admin.match(/^\s*body::before \{[^}]*\}/m)?.[0] ?? "";
  assert.match(layer, /position: fixed; inset: 0; z-index: -1;/);
  assert.match(layer, /url\(\/img\/board\.webp\)/);
  assert.doesNotMatch(admin, /background[^;]*fixed/);
  assert.match(admin, /<h1><img class="emblem" src="\/img\/emblem\.png" width="40" height="40" alt="">Rooms on this server<\/h1>/);
});
