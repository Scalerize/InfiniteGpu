import { readFile, writeFile } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { compile, optimize } from "@tailwindcss/node";

const base = dirname(fileURLToPath(import.meta.url));
const site = resolve(base, "../../landing");
const pages = ["index.html", "404.html", "public-inference-api.html"];
const candidates = new Set();
for (const name of pages) {
  const page = await readFile(resolve(site, name), "utf8");
  for (const match of page.matchAll(/\bclass\s*=\s*"([^"]+)"/g))
    for (const candidate of match[1].split(/\s+/)) if (candidate) candidates.add(candidate);
}
const compiler = await compile(await readFile(resolve(base, "landing.css"), "utf8"), {
  base,
  onDependency() {},
});
const target = resolve(site, "site.css");
const theme = await readFile(resolve(site, "theme.css"), "utf8");
const css = optimize(compiler.build([...candidates].sort()) + "\n" + theme, {
  file: "site.css", minify: true,
}).code.trimEnd() + "\n";
if (process.argv.includes("--check")) {
  if ((await readFile(target, "utf8")).replaceAll("\r\n", "\n") !== css)
    throw new Error("Run npm run build:landing to update the static stylesheet.");
} else {
  await writeFile(target, css);
}
console.log("Landing stylesheet", Buffer.byteLength(css), "bytes");
