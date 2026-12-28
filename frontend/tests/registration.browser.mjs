import assert from "node:assert/strict";
import { mkdir } from "node:fs/promises";
import { launch, mockedDesktop } from "./desktopHarness.mjs";

const output = process.env.IG_SCREENSHOTS || "../output/playwright/registration-verified";
await mkdir(output, { recursive: true });
const { browser, files } = await launch();
try {
  for (const [platform, width, height] of [
    ["desktop", 1366, 820], ["android", 390, 844], ["android-small", 320, 640],
  ]) {
    const mobile = platform.startsWith("android");
    const { context, page, state } = await mockedDesktop(browser, files, null, "/auth/register", false,
      { mobile, version: "2.0.0.0" });
    try {
      await page.setViewportSize({ width, height });
      const choice = page.getByRole("checkbox", { name: /Email me about new models/i });
      const button = name => page.getByRole("button", { name, exact: true });
      const submit = button("Create account");
      const code = page.getByLabel("Verification code");
      const capture = async name => {
        for (const colorScheme of ["light", "dark"]) {
          await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
          await page.locator("html." + colorScheme).waitFor();
          await page.evaluate(async () => {
            await document.fonts.ready;
            await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
          });
          assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
          await page.screenshot({
            path: output + "/" + name + "-" + platform + "-" + colorScheme + ".png",
            fullPage: true, animations: "disabled",
          });
        }
      };
      await choice.waitFor();
      assert(await choice.isChecked());
      assert.equal(await choice.getAttribute("aria-describedby"), null);
      assert(await choice.evaluate(x => x.labels[0].getBoundingClientRect().height >= 44 && !x.required));
      await capture("register");
      await page.locator("#userName").fill("Casey");
      await page.locator("#email").fill("casey@fixtures.scalerize.fr");
      await page.locator("#password").fill("test".repeat(5));
      await page.locator("#confirmPassword").fill("test".repeat(5));
      if (mobile) await choice.uncheck();

      const delay = Promise.withResolvers();
      state.registrationDelay = delay.promise;
      await submit.click();
      try {
        await button("Sending code…").waitFor();
        await capture("sending");
      } finally { delay.resolve(); state.registrationDelay = null; }
      await code.waitFor();
      await capture("code");
      assert.deepEqual(state.newsletterChoices, [!mobile]);
      assert.equal(await code.getAttribute("inputmode"), "numeric");
      assert.equal(await code.getAttribute("autocomplete"), "one-time-code");
      assert.equal(await page.evaluate(() => window.fixtureRuntime.authenticated.includes(true)), false);
      assert(await page.getByRole("button", { name: /Resend in/ }).isDisabled());
      assert(await code.evaluate(x => document.activeElement === x));
      await code.fill("111111");
      await submit.click();
      await page.getByText("Check the code or request a new one.").waitFor();
      await capture("invalid");
      await button("Edit details").click();
      assert.equal(await choice.isChecked(), !mobile);
      assert.equal(await page.locator("#email").inputValue(), "casey@fixtures.scalerize.fr");
      state.resendSeconds = 1;
      await submit.click();
      await code.waitFor();
      const ticket = state.registration.challengeId;
      await code.fill("8765");
      await button("Resend code").click();
      await page.getByRole("button", { name: /Resend in/ }).waitFor();
      assert.notEqual(state.registration.challengeId, ticket);
      assert.equal(await code.inputValue(), "");
      await code.fill("012 345");
      assert.equal(await code.inputValue(), "012345");
      assert.doesNotMatch(JSON.stringify(await context.storageState()), /testtesttest|012345|fixtures\.scalerize/);
      await submit.click();
      await page.waitForURL(url => url.pathname === "/");
      assert.deepEqual(state.newsletterChoices, [!mobile, !mobile, !mobile]);
      assert.equal(state.confirmations, 2);
      assert.deepEqual(state.unexpected, []);
      assert.deepEqual(state.browserErrors, []);
      console.log("PASS", platform, width, height, "two themes, input, edit, retry, resend, confirmation");
    } finally { await context.close(); }
  }
} finally { await browser.close(); }
