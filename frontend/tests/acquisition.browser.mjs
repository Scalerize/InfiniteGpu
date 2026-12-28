import assert from "node:assert/strict";
import { launch, mockedDesktop, origin } from "./desktopHarness.mjs";

const { browser, files } = await launch();
const code = "0123456789abcdef0123456789abcdef";
try {
  for (const mode of ["none", "invalid", "linked", "open"]) {
    const { context, page, state } = await mockedDesktop(browser, files, null, "/auth/register");
    const calls = [];
    const button = name => page.getByRole("button", { name, exact: true });
    const linked = mode === "linked" || mode === "open";
    let registration;
    await page.route("**/api/acquisition/*", async route => {
      const request = route.request();
      calls.push({
        path: new URL(request.url()).pathname, method: request.method(),
        body: request.postDataJSON(), authenticated: request.headers().authorization === "Bearer " + state.token,
      });
      await route.fulfill({ status: 204 });
    });
    const challengeId = crypto.randomUUID();
    await page.route("**/api/auth/register", async route => {
      registration = route.request().postDataJSON();
      await route.fulfill({ status: 202, json: { challengeId, resendSeconds: 60 } });
    });
    await page.route("**/api/auth/register/confirm", async route => {
      assert.deepEqual(route.request().postDataJSON(), { account: registration, challengeId, code: "012345" });
      await route.fulfill({ json: { token: state.token } });
    });
    if (mode === "linked" || mode === "open" || mode === "invalid") {
      if (mode === "open") await page.locator("#userName").waitFor();
      else await page.goto(origin + "/auth/login");
      await page.goto(origin + "/auth/register#" + code + (mode === "invalid" ? "x" : ""));
      await page.waitForURL(origin + "/auth/register");
    }
    assert.equal(await page.getByText(/ad code|ad performance|ad privacy/i).count(), 0);
    await page.locator("#userName").fill("Casey");
    await page.locator("#email").fill("casey@fixtures.scalerize.fr");
    await page.locator("#password").fill("Only-for-tests-123!");
    await page.locator("#confirmPassword").fill("Only-for-tests-123!");
    await button("Create account").click();
    await page.locator("#verificationCode").fill("012345");
    await button("Create account").click();
    await page.waitForURL(origin + "/");
    assert.equal(registration.acquisitionCode, linked ? code : undefined, mode);
    assert.doesNotMatch(JSON.stringify(await context.storageState()), new RegExp(code));
    const expected = mode === "linked" || mode === "open" ? [
      { path: "/api/acquisition/launch", method: "POST", body: { code }, authenticated: false },
    ] : [];
    assert.deepEqual(calls, expected, mode);
    await page.goto(origin + "/settings");
    await button("Share this PC").click();
    await button("Start sharing").click();
    await button("Pause sharing").waitFor();
    if (linked) expected.push({ path: "/api/acquisition/sharing", method: "POST", body: null, authenticated: true });
    assert.deepEqual(calls, expected, mode);
    assert.deepEqual(state.browserErrors, []);
    assert.deepEqual(state.unexpected, []);
    await context.close();
    console.log("PASS signup and sharing attribution", mode);
  }
} finally {
  await browser.close();
}
