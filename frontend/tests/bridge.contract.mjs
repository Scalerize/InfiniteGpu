// Run with node --experimental-strip-types tests/bridge.contract.mjs from frontend.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { readFileSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { bridgeMethods, bridgeVersion, mobileApiOrigin, nativeEvents, webEvents } from "../src/shared/bridgeContract.ts";
import { configureHost, host, requireCreation } from "../src/shared/host.ts";
import { DesktopBridge, listTools, runTool } from "../src/shared/services/DesktopBridge.ts";

const root = new URL("../../", import.meta.url);
const desktop = new URL("desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/", root);
const command = process.env.IG_BRIDGE_TEST_DLL
  ? [process.env.IG_BRIDGE_TEST_DLL, "--snapshot"]
  : ["run", "--project", "tests/InfiniteGPU.ClientBridgeTests", "-c", "Release", "--", "--snapshot"];
const snapshot = execFileSync("dotnet", command, { cwd: fileURLToPath(root), encoding: "utf8", windowsHide: true });
const native = JSON.parse(snapshot.trim().split(/\r?\n/).at(-1));

const sorted = items => [...items].sort();
assert.deepEqual(sorted(native.methods), sorted(Object.keys(bridgeMethods)));
assert.deepEqual(sorted(native.nativeEvents), sorted(nativeEvents));
assert.deepEqual(sorted(native.webEvents), sorted(webEvents));

const registrations = readdirSync(desktop).filter(file => /^MainWindow\..*cs$/.test(file))
  .map(file => readFileSync(new URL(file, desktop), "utf8")).join("\n");
const methods = [...registrations.matchAll(/\.RegisterMethod(?:WithObjects)?\("([^"]+)"/g)].map(match => match[1]);
const events = [...registrations.matchAll(/\.RegisterEventHandler\("([^"]+)"/g)].map(match => match[1]);
assert.deepEqual(sorted(methods), sorted(native.hosts[1].bridgeMethods));
assert.deepEqual(sorted(events), sorted(webEvents));

for (const release of native.hosts) {
  assert.equal(release.bridgeVersion, bridgeVersion);
  configureHost(release);
  assert.equal(host.operatingSystem, release.operatingSystem);
  assert.equal(!!host.pythonGradients, false);
  assert.deepEqual(sorted(native.methods.filter(name => host.acceptsMethod(name))), sorted(release.bridgeMethods));
  if (host.mobile) {
    assert.throws(() => requireCreation());
    assert.equal(host.desktopUpdates, false);
    assert.equal(host.acceptsMethod("OpenStripeConnect"), false);
    assert.equal(host.acceptsMethod("unknown"), false);
  } else {
    requireCreation();
    assert.equal(host.desktopUpdates, true);
  }
}

configureHost(native.hosts[2]);
for (const name of ["hardware:getMetrics", "provider:getSharing", "provider:setSharing", "OpenStripeConnect"])
  assert.equal(host.acceptsMethod(name), false);
assert.equal(mobileApiOrigin(null), "");
for (const origin of ["https://api.infinite-gpu.scalerize.fr", "https://api.mobile-1.test"])
  assert.equal(mobileApiOrigin(origin), origin);
for (const value of ["https://api.test/", "http://api.test", "https://api.test:443", "https://api.test?x=.test",
  "https://api.test.invalid", "https://api@account.test", "https://-api.test", "https://api..test", undefined])
  assert.throws(() => mobileApiOrigin(value));

// A host can advertise additional capabilities. The phone permission ceiling still applies.
configureHost({ ...native.hosts[2], bridgeMethods: native.methods, nativeUpdates: true,
  pythonDelegationVersion: 2 });
const calls = [];
globalThis.window = { DesktopBridge: {
  invoke: async name => { calls.push(name); return true; },
  emit: name => calls.push(name),
} };
for (const method of ["runtime:localModule", "runtime:preparePython", "runtime:quotePython", "runtime:startPython",
  "runtime:prepareModuleTraining", "runtime:prepareTraining", "runtime:prepareHubTraining", "updates:start", "updates:open"])
  await assert.rejects(DesktopBridge.invoke(method), /Windows app/);
DesktopBridge.emit("updates:start");
DesktopBridge.emit("runtime:localModule");
assert.deepEqual(calls, []);
await DesktopBridge.invoke("auth:getSession");
DesktopBridge.emit("app:changeTheme", { isDark: true });
assert.deepEqual(calls, ["auth:getSession", "app:changeTheme"]);
DesktopBridge.on("runtime:pythonProgress", () => assert.fail());
DesktopBridge.on("updates:progress", () => assert.fail());
assert.throws(() => configureHost({ ...native.hosts[2], bridgeMethods: "runtime:startPython" }));
assert.throws(() => configureHost({ ...native.hosts[2], bridgeVersion: 2 }));
assert.throws(() => configureHost({ ...native.hosts[2], operatingSystem: "windows" }));
assert.throws(() => configureHost({ version: "2.0.0.0" }), /Unsupported host/);
assert.throws(() => configureHost(null), /Unsupported host/);
assert.equal(host.mobile, true);
assert.equal(host.acceptsMethod("runtime:localModule"), false);
for (const release of [native.hosts[0], native.hosts[3]]) {
  configureHost({ ...release, bridgeMethods: [] });
  await assert.rejects(listTools(), /Update InfiniteGPU/);
  configureHost(release);
  const operations = [];
  window.DesktopBridge.invoke = async (method, command) => {
    operations.push([method, command]);
    if (method === "tools:run") return new Promise(() => {});
  };
  const stop = new AbortController();
  const running = runTool({ exchangeId: "exchange", call: { id: "c1", type: "function",
    function: { name: "read_page", arguments: "{}" } }, schemaId: "selected", approved: true }, stop.signal);
  stop.abort();
  await assert.rejects(running, { name: "AbortError" });
  assert.deepEqual(operations.map(([name]) => name), ["tools:run", "tools:cancel"]);
  assert.equal(operations[0][1].operationId, operations[1][1].operationId);
}
console.log("PASS C# and React bridge contract, Windows registration parity, mobile permissions and strict startup.");
