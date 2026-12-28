import assert from "node:assert/strict";
import test from "node:test";
import { storageUrl } from "../src/features/requestor/artifacts.ts";

test("isolated Android accepts only HTTPS tickets from its own storage account", () => {
  const production = "https://infinitegpu.blob.core.windows.net/test";
  const isolated = "https://storage.client.infinitegpu.test/test";
  assert.ok(storageUrl(production));
  assert.equal(storageUrl(isolated), undefined);
  globalThis.window = { DesktopBridge: { apiOrigin: "https://client.infinitegpu.test" } };
  try {
    assert.ok(storageUrl(isolated));
    for (const bad of [production, "http://localhost:10000/devstoreaccount1/test",
      "https://storage.other.infinitegpu.test/test", "https://storage.client.infinitegpu.test.invalid/test",
      "https://storage.client.infinitegpu.test:444/test", "https://user@storage.client.infinitegpu.test/test",
      "https://storage.client.infinitegpu.test/test#fragment", "http://storage.client.infinitegpu.test/test"])
      assert.equal(storageUrl(bad, true), undefined);
    globalThis.window.DesktopBridge.apiOrigin = "https://api.infinite-gpu.scalerize.fr";
    assert.ok(storageUrl(production));
    assert.equal(storageUrl(isolated), undefined);
  } finally { delete globalThis.window; }
});
