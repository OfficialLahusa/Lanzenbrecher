// Builds the landing page for Cloudflare (wrangler.jsonc serves build/website): Website/ copied as it is, with the
// operator's details for the imprint and the privacy notice filled in from build variables (LEGAL_NAME, LEGAL_STREET,
// LEGAL_CITY). They are set in Cloudflare's dashboard and never stored in the repository. A page that needs a variable that
// is missing stops the build, so no placeholder ever goes online. Only Node's own modules, no npm packages.
// Run from the repository's top: node tools/build-website.mjs

import { cpSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

export const Variables = ["LEGAL_NAME", "LEGAL_STREET", "LEGAL_CITY"];

const Escapes = { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" };
const escape = (text) => text.replace(/[&<>"']/g, (c) => Escapes[c]);

// A page with every {{VARIABLE}} filled in as text, and the names it needs that are missing, empty or unknown (their
// placeholders stay as they are)
export function fill(html, env) {
  const missing = new Set();
  const filled = html.replace(/\{\{([A-Z_]+)\}\}/g, (placeholder, name) => {
    const value = (env[name] ?? "").trim();
    if (!Variables.includes(name) || value === "") {
      missing.add(name);
      return placeholder;
    }
    return escape(value);
  });
  // Any other {{ (a typo such as {{ LEGAL_NAME }}, {{LEGAL_NAME2}} or a brace missing) would go online as it is, so it
  // counts as missing too, named by what follows it on its line
  for (const match of filled.matchAll(/\{\{(?![A-Z_]+\}\})/g)) {
    const rest = filled.slice(match.index, match.index + 40).split("\n")[0];
    const close = rest.indexOf("}}");
    missing.add(close >= 0 ? rest.slice(0, close + 2) : rest.slice(0, 30));
  }
  return { html: filled, missing: [...missing] };
}

// Every file below a folder
function files(folder) {
  return readdirSync(folder, { withFileTypes: true }).flatMap((entry) =>
    entry.isDirectory() ? files(join(folder, entry.name)) : [join(folder, entry.name)]);
}

// source copied to target (emptied first), its pages filled in. The names of the variables that are missing
export function build(source, target, env) {
  rmSync(target, { recursive: true, force: true });
  cpSync(source, target, { recursive: true });
  const missing = new Set();
  for (const file of files(target).filter((f) => f.endsWith(".html"))) {
    const page = fill(readFileSync(file, "utf8"), env);
    page.missing.forEach((name) => missing.add(name));
    writeFileSync(file, page.html);
  }
  return [...missing].sort();
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
  const missing = build(join(root, "Website"), join(root, "build", "website"), process.env);
  if (missing.length > 0) {
    console.error(`Missing build variables: ${missing.join(", ")}. Set them in Cloudflare (the Worker's Settings > Build > Variables).`);
    process.exit(1);
  }
  console.log("build/website is ready.");
}
