import { readFile, writeFile } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { compile, optimize } from "@tailwindcss/node";

const base = dirname(fileURLToPath(import.meta.url));
const site = resolve(base, "../../../InfiniteGPU.Site/landing");
const pages = ["index.html", "404.html", "privacy-policy.html", "terms-of-use.html", "providers.html", "requesters.html", "public-inference-api.html"];
const candidates = new Set();
const assets = new Set(["site.css"]);
for (const name of pages) {
  const page = await readFile(resolve(site, name), "utf8");
  if (["index.html", "providers.html", "requesters.html"].includes(name)) {
    if (page.split('src="/android.js"').length !== 2 ||
        !page.includes('itemprop="downloadUrl" href="/releases/stable/InfiniteGPU.Desktop-') ||
        !page.includes('id="windows-installer-note"')) throw new Error("Missing installer entry point in " + name);
    if (page.includes(".apk")) throw new Error("Android downloads require a validated release: " + name);
  }
  // The public proxy can ignore query strings when caching stylesheets and scripts.
  for (const match of page.matchAll(/(?:href|src)="\/((?:site|acquisition)-\d+\.\d+\.\d+\.(?:css|js))"/g))
    assets.add(match[1]);
  for (const match of page.matchAll(/\bclass\s*=\s*"([^"]+)"/g))
    for (const candidate of match[1].split(/\s+/)) if (candidate) candidates.add(candidate);
}
// The public site serves this file as-is. Catch missing or empty assets before publication.
if (!(await readFile(resolve(site, "android.js"), "utf8")).trim()) throw new Error("Missing Android download script");
const compiler = await compile(await readFile(resolve(base, "landing.css"), "utf8"), {
  base,
  onDependency() {},
});
const theme = await readFile(resolve(site, "theme.css"), "utf8");
const css = optimize(compiler.build([...candidates].sort()) + "\n" + theme, {
  file: "site.css", minify: true,
}).code.trimEnd() + "\n";
for (const name of assets) {
  const target = resolve(site, name);
  const contents = name.endsWith(".css") ? css : await readFile(resolve(site, "acquisition.js"), "utf8");
  if (process.argv.includes("--check")) {
    if ((await readFile(target, "utf8")).replaceAll("\r\n", "\n") !== contents.replaceAll("\r\n", "\n"))
      throw new Error("Run npm run build:landing to update " + name);
  } else {
    await writeFile(target, contents);
  }
}
console.log("Landing stylesheet", Buffer.byteLength(css), "bytes");
