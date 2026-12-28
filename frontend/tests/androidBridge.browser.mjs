/** Exercise the Android bootstrap with its real local origin, web bundle and simulated native port. */
import assert from "node:assert/strict";
import { setTimeout as delay } from "node:timers/promises";
import { readFile } from "node:fs/promises";
import { launch } from "./desktopHarness.mjs";

const client = "https://appassets.androidplatform.net";
const isolated = "https://api.mobile.test";
const script = (await readFile(new URL("../../mobile/InfiniteGPU.Mobile/Bridge/LocalClient.Script.cs", import.meta.url), "utf8"))
  .split('"""')[1];
const { browser, files } = await launch();
const account = { sub: "fixture-mobile", role: "Provider", unique_name: "Casey", email: "casey@example.test" };
const token = "fixture." + Buffer.from(JSON.stringify(account)).toString("base64url") + ".offline";

async function check(api) {
  const context = await browser.newContext({
    viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, serviceWorkers: "block", reducedMotion: "reduce",
  });
  const errors = [], requests = [], calls = [], sockets = [];
  let session = null, expired = false, reject = true, handshakes = 0;
  let documentId, last;
  let sharingAllowed = true;
  await context.exposeFunction("dispatchAndroid", message => {
    const { name, type, requestId, payload } = message;
    if (message.documentId !== documentId || Number(requestId) !== ++last || message.version !== 1)
      errors.push("Invalid document or sequence");
    calls.push(name);
    if (type === "event") return;
    if (name === "app:getVersion") return {
      bridgeVersion: 1, version: "2.0.0.0", deviceKind: "phone", operatingSystem: "android",
      bridgeMethods: api ? ["hardware:getMetrics", "provider:getSharing", "provider:setSharing"] : [],
    };
    if (name === "auth:getSession") return session;
    if (name === "auth:setToken") {
      if (!api || (payload.token && (payload.token !== token || payload.user?.id !== account.sub)) ||
          !Number.isSafeInteger(payload.revision)) errors.push("Invalid native session change");
      if (payload.token && reject) return false;
      session = payload.token ? { token, user: payload.user } : null;
      return true;
    }
    if (name === "device:getIdentifier") return { identifier: "android-client" };
    if (name === "provider:getSharing") return {
      signedIn: !!session, sharingAllowed, enabled: false, configured: true, connected: false,
      completedLastHour: 0, generation: 1, firstSetup: true, minimumGrossHourly: 0,
      capacity: { ramGiB: 2, cacheGiB: 16, threads: 4, ready: true }, ramGiB: 2, cacheGiB: 1, threads: 1,
      direct: true, accelerators: true,
    };
    if (name === "hardware:getMetrics") return {
      metricsVersion: 2, timestamp: new Date().toISOString(), calibratedAt: new Date().toISOString(),
      cpuCores: 8, cpuGflops: 24.5, memoryTotalGb: 8, memoryAvailableGb: 3, gpuName: "Samsung Xclipse 920",
      storageTotalGb: 128, storageFreeGb: 44, gpuGflops: null, npuVerified: false,
      networkDownlinkMbps: 24, networkUplinkMbps: 6,
    };
    if (name === "runtime:getState") return { runtimeReady: false, isDevelopment: false };
    errors.push("Unavailable native method " + name);
    return null;
  });
  await context.addInitScript(() => {
    window.InfiniteGpuHost = {
      async postMessage(raw) {
        const message = JSON.parse(raw);
        const payload = await window.dispatchAndroid(message);
        if (message.type !== "method") return;
        this.onmessage({ data: JSON.stringify({ type: "response", documentId: message.documentId,
          requestId: message.requestId, payload }) });
      },
    };
  });

  await context.routeWebSocket(/.*/, ws => {
    const url = new URL(ws.url());
    if (!api || url.origin !== "wss://api.mobile.test" || url.pathname !== "/taskhub") {
      errors.push("Unexpected socket");
      return ws.close();
    }
    sockets.push(ws);
    ws.onMessage(data => {
      for (const raw of String(data).split("\x1e").filter(Boolean)) {
        const message = JSON.parse(raw);
        if (message.protocol === "json") {
          handshakes++;
          ws.send("{}\x1e");
        }
        if (message.target === "ObserveAvailableTasks" && message.arguments?.length === 0) {
          ws.send(JSON.stringify({ type: 3, invocationId: message.invocationId, result: null }) + "\x1e");
        } else if (message.target) errors.push("Unexpected worker subscription " + message.target);
      }
    });
  });
  await context.route("**/*", async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.origin === client && request.isNavigationRequest()) {
      documentId = crypto.randomUUID();
      last = 0;
      const boot = script.replace("__DOCUMENT_ID__", documentId)
        .replace("__API_ORIGIN__", JSON.stringify(api)).replace("__OFFLINE__", String(!api));
      const html = String(await files("index.html")).replace("<head>", '<head><script nonce="bW9iaWxl">' + boot + "</script>");
      const connect = api ? api + " wss://api.mobile.test https://storage.api.mobile.test" : "'none'";
      return route.fulfill({ contentType: "text/html", body: html, headers: {
        "Content-Security-Policy": "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; " +
          "form-action 'none'; frame-src 'none'; object-src 'none'; worker-src " + client + "/assets/; connect-src " + connect +
          "; script-src 'self' 'nonce-bW9iaWxl'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
          "font-src 'self' data:; media-src 'self' blob:",
      } });
    }
    if (url.origin === client && /^\/assets\/[\w.-]+$/.test(url.pathname)) {
      const file = await files(url.pathname.slice(1));
      const contentType = url.pathname.endsWith(".css") ? "text/css" :
        url.pathname.endsWith(".png") ? "image/png" : "text/javascript";
      return route.fulfill({ contentType, body: typeof file === "string" ? file : Buffer.from(file) });
    }
    if (url.origin !== api) {
      errors.push("Unexpected origin " + url.origin);
      return route.abort();
    }
    const headers = {
      "Access-Control-Allow-Origin": client, "Access-Control-Allow-Credentials": "true",
      "Access-Control-Allow-Headers": request.headers()["access-control-request-headers"] ?? "authorization,content-type",
      "Access-Control-Allow-Methods": "OPTIONS, GET, POST",
    };
    if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
    requests.push(url.pathname);
    const json = (body, status = 200) => route.fulfill({ json: body, status, headers });
    if (url.pathname === "/api/auth/recaptcha") return json({ enabled: false });
    if (url.pathname === "/api/auth/login") {
      if (request.method() !== "POST" || request.headers().authorization) errors.push("Invalid login");
      return json({ token });
    }
    if (request.headers().authorization !== "Bearer " + token) errors.push("Missing authorization");
    if (expired) return json({ error: "Please sign in again." }, 401);
    switch (url.pathname) {
      case "/taskhub/negotiate":
        return json({ connectionId: crypto.randomUUID(), connectionToken: crypto.randomUUID(), negotiateVersion: 1,
          availableTransports: [{ transport: "WebSockets", transferFormats: ["Text", "Binary"] }] });
      case "/api/subtasks/history": return json([]);
      case "/api/subtasks/devices":
        return json({ items: [], next: null });
      case "/api/tasks/requestor-intake":
        return json({ connectedNodes: 1, tasksPerHour: 5, totalProvidedTasks: 5, availableTasks: 0,
          providerEarningsUsd24h: 0, completionCountLastHour: 1, measuredAtUtc: new Date().toISOString() });
      case "/api/account/deletion-requests":
        assert.equal(request.method(), "POST");
        return json({ id: crypto.randomUUID() }, 202);
      case "/api/finance/summary":
        return json({ balance: 12, withdrawableBalance: 1, minimumSettlementUsd: 30, userInfo: {}, ledgerEntries: [] });
      default:
        errors.push("Unexpected endpoint " + url.pathname);
        return json({}, 404);
    }
  });

  const page = await context.newPage();
  page.setDefaultTimeout(30000);
  page.on("pageerror", error => errors.push(error.message));
  const capture = async name => {
    if (process.env.IG_SCREENSHOTS)
      await page.screenshot({ path: process.env.IG_SCREENSHOTS + "/android-" + name + ".png", animations: "disabled" });
  };
  const login = page.getByRole("button", { name: "Sign in", exact: true });
  const resume = () => page.evaluate(documentId => window.InfiniteGpuHost.onmessage({ data: JSON.stringify({
    type: "event", documentId, name: "app:resume", payload: null,
  }) }), documentId);
  const dashboard = async count => {
    await page.getByRole("heading", { name: "My devices" }).waitFor();
    await page.locator('section[aria-labelledby="network-heading"] dd').filter({ hasText: /^5$/ }).waitFor();
    const timeout = Date.now() + 15000;
    while (handshakes < count && Date.now() < timeout) await delay(50);
    assert.equal(handshakes, count, "Each document must own just one SignalR observer");
  };
  try {
    await page.goto(client + "/");
    await login.waitFor();
    assert.doesNotMatch(await page.locator("body").innerText(), /share your device/i);
    await capture("login-390");
    assert.equal(await page.locator("html").getAttribute("data-device-kind"), "phone");
    assert.equal(await page.evaluate(() => window.DesktopBridge.apiOrigin), api);
    assert.ok(await page.evaluate(() => Object.isFrozen(window.DesktopBridge)));
    assert.deepEqual(calls.slice(0, 2), ["app:getVersion", "auth:getSession"]);
    if (!api) {
      await page.getByText("Offline preview.", { exact: false }).waitFor();
      assert.ok(await page.locator("input[type=email]").isDisabled());
      assert.ok(await page.locator("input[type=password]").isDisabled());
      assert.deepEqual(requests, []);
      assert.deepEqual(errors, []);
      console.log("PASS Android offline preview, disabled sign-in, no external traffic.");
      return;
    }
    await page.locator("input[type=email]").fill(account.email);
    await page.locator("input[type=password]").fill(crypto.randomUUID());
    await login.click();
    await page.getByRole("alert").waitFor();
    assert.equal(session, null);
    reject = false;
    await login.click();
    await dashboard(1);
    const sharingCard = page.getByRole("region", { name: "This phone", exact: true });
    const share = sharingCard.getByRole("button", { name: "Share this phone" });
    await share.waitFor();
    await sharingCard.getByRole("link", { name: "View tasks" }).waitFor();
    await capture("home-bridge-sharing-390");
    const device = page.locator('section[aria-labelledby="devices-heading"] button').filter({ hasText: "This phone" });
    await device.click();
    await page.getByText(/24[.,]5 GFLOP\/s/).waitFor();
    await page.getByText(/24 Mbps down/).waitFor();
    await page.getByText(/6 Mbps up/).waitFor();
    await capture("home-bridge-390");
    await page.setViewportSize({ width: 390, height: 1120 });
    await capture("home-bridge-details");
    await page.setViewportSize({ width: 390, height: 844 });
    sharingAllowed = false;
    await resume();
    await sharingCard.waitFor({ state: "detached" });
    await capture("home-bridge-disabled");
    const menu = page.getByRole("button", { name: "Toggle navigation menu" });
    await menu.click();
    await page.getByRole("link", { name: "Provider tasks", exact: true }).waitFor();
    assert.equal(await page.getByText("Share your device", { exact: true }).count(), 0);
    await capture("navigation-disabled");
    await menu.click();
    assert.equal(session?.user.id, account.sub);
    assert.equal(await page.getByRole("button", { name: "Share this phone" }).count(), 0);
    assert.ok(await page.evaluate(() => !localStorage.getItem("infinitegpu.auth.token") &&
      !localStorage.getItem("infinitegpu.auth.user")));
    await page.reload();
    await dashboard(2);
    const requested = page.waitForRequest(isolated + "/api/tasks/requestor-intake");
    await resume();
    await requested;
    assert.equal(sockets.length, 2, "Resume must not start a second observer");
    await page.goto(client + "/tasks");
    await page.getByText("No subtasks yet", { exact: true }).waitFor();
    assert.equal(await page.getByText(/Manage sharing/).count(), 0);
    await capture("history-disabled");
    await page.goto(client + "/finance");
    await page.getByText("Payments and withdrawals are unavailable on this device.").waitFor();
    assert.equal(await page.getByRole("button", { name: /New Settlement|Top Up/ }).count(), 0);
    await capture("finance-readonly");
    await page.goto(client + "/settings");
    const action = name => page.getByRole("button", { name, exact: true });
    await action("Delete account").click();
    await action("Request deletion").scrollIntoViewIfNeeded();
    await capture("deletion-confirm");
    await action("Cancel").click();
    const deletions = () => requests.filter(path => path === "/api/account/deletion-requests").length;
    assert.equal(deletions(), 0);
    await action("Delete account").click();
    await action("Request deletion").click();
    await page.getByText(/Request received/).waitFor();
    assert.equal(deletions(), 1);
    await capture("deletion-received");
    await page.goto(client + "/finance");
    await page.getByText("Payments and withdrawals are unavailable on this device.").waitFor();
    expired = true;
    await resume();
    await login.waitFor();
    assert.equal(session, null);
    assert.deepEqual(errors, []);
    console.log("PASS Android test origin, login veto, secure restore, resume, capability gates and expiry.");
  } catch (error) {
    console.error((await page.locator("body").ariaSnapshot()).slice(-900), errors, requests);
    throw error;
  } finally { await context.close(); }
}

try {
  await check(null);
  await check(isolated);
} finally { await browser.close(); }
