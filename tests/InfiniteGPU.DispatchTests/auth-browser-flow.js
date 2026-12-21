// Run via playwright-cli run-code --filename from the parent of the synthetic finance-dist Vite build.
async page => {
  const local = 'http://127.0.0.1:41672';
  const unexpected = [];
  let resets = 0;
  await page.context().route('**/*', async route => {
    const request = route.request();
    const url = request.url();
    if (!url.startsWith(local + '/')) {
      unexpected.push('external request');
      return route.abort('blockedbyclient');
    }
    const path = url.slice(local.length).split('?')[0];
    if (path === '/reset-password' || path === '/auth/reset-password')
      return route.fulfill({ path: 'finance-dist/index.html' });
    if (/^\/assets\/[a-zA-Z0-9._-]+\.(js|css|png)$/.test(path))
      return route.fulfill({ path: 'finance-dist' + path });
    if (path === '/api/auth/reset-password' && request.method() === 'POST') {
      const body = request.postDataJSON();
      if (body.email !== 'ui+test@example.invalid' || body.token !== 'test+/=' || body.newPassword !== 'SyntheticA1!' ||
          request.headers().authorization !== undefined || request.headers().referer !== undefined) {
        unexpected.push('reset payload');
        return route.fulfill({ status: 400, json: { error: 'Unexpected payload' } });
      }
      resets++;
      return route.fulfill({ json: { message: 'Success' } });
    }
    return route.fulfill({ status: 404, body: '' });
  });
  await page.addInitScript(() => {
    localStorage.setItem('infinitegpu.auth.token', 'synthetic');
    localStorage.setItem('infinitegpu.auth.user', JSON.stringify({
      id: 'ui-account', role: 'Provider', userName: 'Test', email: 'ui+test@example.invalid',
    }));
    window.nativeCleared = false;
    window.DesktopBridge = {
      async invoke(method, payload) {
        if (method === 'auth:setToken' && payload?.token === null) window.nativeCleared = true;
        return null;
      },
      on() {}, off() {}, emit() {}, getDeviceIdentifier: async () => null,
    };
  });
  for (const [path, separator] of [['/reset-password', '#'], ['/auth/reset-password', '?']]) {
    await page.goto(local + path + separator + 'email=ui%2Btest%40example.invalid&token=test%2B%2F%3D');
    await page.waitForURL(local + path, { timeout: 5000 });
    const button = page.getByRole('button', { name: 'Reset password' });
    await button.waitFor({ timeout: 5000 });
    if (!await button.isEnabled()) throw new Error('Reset link was not accepted');
    await page.locator('#newPassword').fill('SyntheticA1!');
    await page.locator('#confirmPassword').fill('SyntheticA1!');
    await button.click();
    await page.waitForFunction(() => window.nativeCleared && !localStorage.getItem('infinitegpu.auth.token'), undefined,
      { timeout: 5000 });
    if (await page.evaluate(() => JSON.stringify([localStorage, sessionStorage, history.state]).includes('test+/=')))
      throw new Error('Unexpected reset credential retention');
  }
  if (resets !== 2 || unexpected.length) throw new Error('Unexpected requests during reset');
  return 'OK fragment and legacy query, URL cleanup, explicit reset, native sign-out, no external scripts';
}
