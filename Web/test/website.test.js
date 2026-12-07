// The landing page's build (tools/build-website.mjs): the operator's details for the imprint and the privacy notice come
// from build variables, escaped, and a page that needs one that is missing stops the build. Run with: npm test (in Web/)

import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { spawnSync } from "node:child_process";
import { Variables, fill, build } from "../../tools/build-website.mjs";

const all = { LEGAL_NAME: "Ada Lovelace", LEGAL_STREET: "Musterstraße 1", LEGAL_CITY: "12345 Musterstadt" };

test("the placeholders are filled in, as text that can't become markup", () => {
  const { html, missing } = fill("<p>{{LEGAL_NAME}}<br>{{LEGAL_STREET}}<br>{{LEGAL_CITY}}</p>", { ...all, LEGAL_NAME: "A & B <i>" });
  assert.deepEqual(missing, []);
  assert.equal(html, "<p>A &amp; B &lt;i&gt;<br>Musterstraße 1<br>12345 Musterstadt</p>");
});

test("a variable that is missing, empty or unknown is reported and its placeholder kept", () => {
  const { html, missing } = fill("{{LEGAL_NAME}} {{LEGAL_STREET}} {{LEGAL_CITY}} {{LEGAL_PHONE}}", { LEGAL_NAME: "Ada", LEGAL_STREET: "  " });
  assert.deepEqual(missing.sort(), ["LEGAL_CITY", "LEGAL_PHONE", "LEGAL_STREET"]);
  assert.equal(html, "Ada {{LEGAL_STREET}} {{LEGAL_CITY}} {{LEGAL_PHONE}}");
});

test("a placeholder with a typo stops the build too, instead of going online as it is", () => {
  const all = { LEGAL_NAME: "Ada", LEGAL_STREET: "Road 1", LEGAL_CITY: "Town" };
  assert.deepEqual(fill("<p>{{ LEGAL_NAME }}</p>", all).missing, ["{{ LEGAL_NAME }}"]);
  assert.deepEqual(fill("<p>{{LEGAL_NAME2}}</p>", all).missing, ["{{LEGAL_NAME2}}"]);
  assert.deepEqual(fill("<p>{{LEGAL_NAME</p>", all).missing, ["{{LEGAL_NAME</p>"]);
  // However long the line goes on after it
  assert.equal(fill(`<p>{{LEGAL_NAME} ${"x".repeat(60)}</p>`, all).missing.length, 1);
  assert.deepEqual(fill("<p>{{LEGAL_NAME}}, {{LEGAL_CITY}}</p>", all).missing, []);
});

test("the build copies every file, fills the pages and names what is missing", () => {
  const source = mkdtempSync(join(tmpdir(), "website-src-"));
  const target = join(mkdtempSync(join(tmpdir(), "website-out-")), "site");
  mkdirSync(join(source, "img"));
  writeFileSync(join(source, "index.html"), "<p>no details here</p>");
  writeFileSync(join(source, "impressum.html"), "<p>{{LEGAL_NAME}}, {{LEGAL_CITY}}</p>");
  writeFileSync(join(source, "img", "a.webp"), "binary");
  writeFileSync(join(source, "_headers"), "/*\n  X-Content-Type-Options: nosniff\n");
  assert.deepEqual(build(source, target, all), []);
  assert.equal(readFileSync(join(target, "impressum.html"), "utf8"), "<p>Ada Lovelace, 12345 Musterstadt</p>");
  assert.equal(readFileSync(join(target, "img", "a.webp"), "utf8"), "binary");
  assert.deepEqual(readdirSync(target).sort(), ["_headers", "img", "impressum.html", "index.html"]);
  assert.deepEqual(build(source, target, { LEGAL_NAME: "Ada" }), ["LEGAL_CITY"]);
});

test("the site's own pages use only the known variables, and the legal pages use all of them", () => {
  const website = fileURLToPath(new URL("../../Website/", import.meta.url));
  const placeholders = new Set();
  for (const file of readdirSync(website).filter((f) => f.endsWith(".html"))) {
    const html = readFileSync(join(website, file), "utf8");
    assert.deepEqual(fill(html, Object.fromEntries(Variables.map((v) => [v, "x"]))).missing, [], file);
    for (const [, name] of html.matchAll(/\{\{([A-Z_]+)\}\}/g)) placeholders.add(name);
  }
  assert.deepEqual([...placeholders].sort(), [...Variables].sort());
});

test("a variable outside the list is never filled in, even when the build's environment has it", () => {
  const { html, missing } = fill("<p>{{PATH}}</p>", { ...all, PATH: "/usr/bin" });
  assert.deepEqual(missing, ["PATH"]);
  assert.equal(html, "<p>{{PATH}}</p>");
});

test("the build empties its folder first, so nothing stale goes online", () => {
  const source = mkdtempSync(join(tmpdir(), "website-src-"));
  const target = join(mkdtempSync(join(tmpdir(), "website-out-")), "site");
  writeFileSync(join(source, "index.html"), "<p>new</p>");
  mkdirSync(target);
  writeFileSync(join(target, "old.html"), "<p>stale</p>");
  build(source, target, all);
  assert.deepEqual(readdirSync(target), ["index.html"]);
});

test("run as a command without the variables, the build fails and names them", () => {
  const script = fileURLToPath(new URL("../../tools/build-website.mjs", import.meta.url));
  const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !name.startsWith("LEGAL_")));
  const run = spawnSync(process.execPath, [script], { env, encoding: "utf8" });
  assert.equal(run.status, 1);
  assert.match(run.stderr, /LEGAL_CITY, LEGAL_NAME, LEGAL_STREET/);
});
