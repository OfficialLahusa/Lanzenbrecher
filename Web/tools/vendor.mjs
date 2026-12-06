// Bundles Discord's Embedded App SDK into vendor/discord-sdk.js (one ES module, imported by the page only inside Discord)
// and writes the licences of every package the bundle holds next to it, since the bundle keeps none of their notices.
// Run with `npm run vendor` after `npm ci --ignore-scripts`.
import { build } from "esbuild";
import { existsSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";

const out = "vendor/discord-sdk.js";
const notices = "vendor/discord-sdk.LICENSES.txt";
const result = await build({
  entryPoints: ["node_modules/@discord/embedded-app-sdk/output/index.mjs"],
  bundle: true,
  format: "esm",
  minify: true,
  legalComments: "eof",
  outfile: out,
  metafile: true,
  banner: { js: "/* Discord's Embedded App SDK and the packages it uses, bundled. Their licences: discord-sdk.LICENSES.txt */" },
});

// The packages behind the bundle's inputs: the SDK, and the ones its own build already holds (output/lib/NAME/...)
const sdk = "@discord/embedded-app-sdk";
const packages = new Set();
for (const input of Object.keys(result.metafile.inputs)) {
  const own = input.match(/output\/lib\/((?:@[^/]+\/)?[^/]+)\//);
  const plain = input.match(/node_modules\/((?:@[^/]+\/)?[^/]+)\//);
  if (own) packages.add(own[1]);
  else if (plain) packages.add(plain[1]);
}

// Each one's name, licence and the licence's text from its own files (the SDK with its version). tslib comes only inside
// the SDK's build, with its licence as the file's first comment
const rule = "=".repeat(78);
let text = "Third-party code in discord-sdk.js, bundled from npm by Web/tools/vendor.mjs.\n";
const named = [];
for (const name of [...packages].sort()) {
  let heading, licence;
  if (existsSync(join("node_modules", name, "package.json"))) {
    const dir = join("node_modules", name);
    const { version, license } = JSON.parse(readFileSync(join(dir, "package.json"), "utf8"));
    const file = readdirSync(dir).find((f) => /^licen[cs]e/i.test(f));
    if (!file) throw new Error(`${name} has no licence file`);
    // The SDK's build holds its own copies of the others, whose versions the installed ones need not match
    heading = name === sdk ? `${name} ${version} (${license})` : `${name} (${license}), as included in ${sdk}`;
    licence = readFileSync(join(dir, file), "utf8");
  } else if (name === "tslib") {
    const source = readFileSync(join("node_modules", sdk, "output", "lib", "tslib", "tslib.es6.mjs"), "utf8");
    const comment = source.match(/^\/\*+\s*([\s\S]*?)\*+\s*\*\//);
    if (!comment) throw new Error("tslib's licence comment is missing");
    heading = `tslib (0BSD), as included in ${sdk}`;
    licence = comment[1];
  } else {
    throw new Error(`no licence found for ${name}`);
  }
  text += `\n${rule}\n${heading}\n${rule}\n\n${licence.trim()}\n`;
  named.push(name);
}
writeFileSync(notices, text);
console.log(`${out}, ${notices}: ${named.join(", ")}`);
