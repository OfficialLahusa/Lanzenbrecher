// The legal pages of lanzenbrecher.de: the imprint (German), the privacy notice and the terms of service in German and in
// English (Discord asks an app for links to the last two), each translation matching its original in sections and outside
// links and linking it, the footers linking the pages of their language, the landing page and the game's screens the
// English ones, and their text without semicolons. Run with: npm test (in Web/)
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const website = fileURLToPath(new URL("../../Website/", import.meta.url));
const page = (name) => readFileSync(join(website, `${name}.html`), "utf8");
const links = (html) => new Set([...html.matchAll(/href="([^"]*)"/g)].map((m) => m[1]));
const footer = (html) => links(html.match(/<footer>[\s\S]*?<\/footer>/)?.[0] ?? "");
const sections = (html) => [...html.matchAll(/<h2>/g)].length;
// The pages and their languages, and each English page's German original
const German = ["impressum", "datenschutz", "nutzungsbedingungen"];
const English = ["privacy", "terms"];
const Original = { privacy: "datenschutz", terms: "nutzungsbedingungen" };
const Titles = { nutzungsbedingungen: "Nutzungsbedingungen", privacy: "Privacy Policy", terms: "Terms of Service" };

test("the terms of service, in German and in English, name the operator, the game and Discord's own terms", () => {
  for (const name of ["nutzungsbedingungen", "terms"]) {
    const html = page(name);
    assert.match(html, new RegExp(`<html lang="${name === "terms" ? "en" : "de"}">`), name);
    assert.match(html, new RegExp(`<title>${Titles[name]}: Lanzenbrecher</title>`), name);
    assert.match(html, new RegExp(`<h1>${Titles[name]}</h1>`), name);
    assert.match(html, /<meta name="robots" content="noindex">/, name);
    // The operator from the build variables, as in the imprint
    assert.match(html, /\{\{LEGAL_NAME\}\}/, name);
    assert.match(html, /play\.lanzenbrecher\.de/, name);
    for (const url of ["/impressum", "https://discord.com/terms", "https://discord.com/guidelines", "mailto:contact@lanzenbrecher.de"]) {
      assert.ok(links(html).has(url), `${name}: ${url}`);
    }
  }
  assert.ok(links(page("nutzungsbedingungen")).has("/datenschutz"));
  assert.ok(links(page("terms")).has("/privacy"));
});

test("each English page translates its German original: the same sections, details, outside links and date, linking each other", () => {
  const months = { December: "Dezember", January: "Januar" };
  for (const [english, german] of Object.entries(Original)) {
    const en = page(english), de = page(german);
    assert.match(en, /<html lang="en">/, english);
    assert.equal(sections(en), sections(de), english);
    assert.deepEqual([...en.matchAll(/\{\{([A-Z_]+)\}\}/g)].map((m) => m[1]), [...de.matchAll(/\{\{([A-Z_]+)\}\}/g)].map((m) => m[1]), english);
    const outside = (html) => [...links(html)].filter((url) => /^(https?:|mailto:)/.test(url)).sort();
    assert.deepEqual(outside(en), outside(de), english);
    // Each names the other in its language, near the top
    assert.match(en, new RegExp(`<p class="translation"><a href="/${german}" lang="de">Deutsche Fassung</a></p>`), english);
    assert.match(de, new RegExp(`<p class="translation"><a href="/${english}" lang="en">English version</a></p>`), german);
    const [, month, year] = en.match(/<p>Last updated: ([A-Z][a-z]+) (\d{4})<\/p>/) ?? [];
    assert.ok(month, english);
    assert.match(de, new RegExp(`<p>Stand: ${months[month]} ${year}</p>`), german);
  }
});

test("the terms and the privacy notice name every way to play, in both languages: the browser, Discord and the desktop client", () => {
  const client = { terms: "desktop client", privacy: "desktop client", nutzungsbedingungen: "Desktop-Client", datenschutz: "Desktop-Client" };
  const numbered = (html, n) => html.slice(html.indexOf(`<h2>${n}. `), html.indexOf(`<h2>${n + 1}. `));
  for (const name of ["terms", "nutzungsbedingungen"]) {
    // The sentence before the first section says what the terms apply to
    const scope = page(name).split("<h2>")[0];
    for (const way of ["Browser", "Discord", client[name]]) assert.match(scope, new RegExp(way, "i"), `${name}: ${way}`);
  }
  for (const name of ["privacy", "datenschutz"]) {
    // Both make an identifier (section 3) and keep it on the player's device (section 5, the client in its settings file)
    for (const n of [3, 5]) for (const way of ["Browser", client[name]]) assert.match(numbered(page(name), n), new RegExp(way, "i"), `${name} ${n}: ${way}`);
    assert.match(numbered(page(name), 5), /settings\.json/, name);
  }
});

test("the privacy notice names every use of the IP address: connections and open games per address, and the block", () => {
  // Rooms.MaxConnectionsPerAddress, Rooms.MaxRoomsPerAddress and LockoutSeconds (Simulation/ServerConfig.cs)
  assert.match(page("privacy"), /your IP address, to limit the number of connections and open games per address and to block an address for 5 minutes/);
  assert.match(page("datenschutz"), /Ihre IP-Adresse, um die Zahl der Verbindungen und offenen Spiele je Adresse zu begrenzen und Adressen [^<]* für 5 Minuten zu sperren/);
});

test("the footers link the legal pages of their own language and the start, the landing page the English ones", () => {
  const home = footer(page("index"));
  for (const path of ["impressum", ...English]) assert.ok(home.has(`/${path}`), `index to ${path}`);
  const pages = { impressum: ["datenschutz", "nutzungsbedingungen"], datenschutz: ["impressum", "nutzungsbedingungen"],
    nutzungsbedingungen: ["impressum", "datenschutz"], privacy: ["impressum", "terms"], terms: ["impressum", "privacy"] };
  for (const [path, others] of Object.entries(pages)) {
    const own = footer(page(path));
    assert.deepEqual([...own].sort(), ["/", ...others.map((o) => `/${o}`)].sort(), path);
  }
});

test("the game's screens, in the browser and in Discord, link the imprint and the English privacy notice and terms", () => {
  const rooms = readFileSync(fileURLToPath(new URL("../src/rooms.js", import.meta.url)), "utf8");
  const legal = rooms.match(/function legalLinks\(ctx\) \{[\s\S]*?\n\}/)?.[0] ?? "";
  for (const [label, path] of [["Impressum", "impressum"], ["Privacy", "privacy"], ["Terms", "terms"]]) {
    assert.ok(legal.includes(`outLink(ctx, "${label}", "https://lanzenbrecher.de/${path}")`), label);
  }
});

test("the legal pages' text, written in the operator's voice, has no semicolons", () => {
  for (const path of [...German, ...English]) {
    const text = page(path).replace(/<style>[\s\S]*?<\/style>/, "").replace(/<[^>]*>/g, " ").replace(/&[#a-z0-9]+;/gi, " ");
    const at = text.indexOf(";");
    assert.ok(at < 0, `${path}: ${text.slice(Math.max(0, at - 60), at + 20)}`);
  }
});
