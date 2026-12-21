// Run via playwright-cli run-code --filename from the parent of the synthetic finance-dist Vite build.
// No page request is forwarded to a network, including analytics, Stripe, images or the API.
async page => {
  const local = 'http://127.0.0.1:41672';
  await page.context().route('**/*', async route => {
    const url = route.request().url();
    if (url === 'https://js.stripe.com/v3/')
      return route.fulfill({ body: 'window.Stripe = window.syntheticStripe;', contentType: 'application/javascript' });
    if (url.startsWith('https://www.clarity.ms/'))
      return route.fulfill({ body: '', contentType: 'application/javascript' });
    if (!url.startsWith(local + '/')) return route.abort('blockedbyclient');
    const path = url.slice(local.length).split('?')[0];
    if (path === '/finance' || path === '/stripe-connect.html')
      return route.fulfill({ path: path === '/finance' ? 'finance-dist/index.html' : 'finance-dist/stripe-connect.html' });
    if (/^\/assets\/[a-zA-Z0-9._-]+\.(js|css|png)$/.test(path))
      return route.fulfill({ path: 'finance-dist' + path });
    return route.fulfill({ status: 404, body: '' });
  });
  await page.addInitScript(() => {
    if (window.location.origin !== 'http://127.0.0.1:41672' || window.location.pathname !== '/finance') return;
    localStorage.setItem('infinitegpu.auth.token', 'synthetic');
    localStorage.setItem('infinitegpu.auth.user', JSON.stringify({ id: 'ui-seller', role: 'Provider', userName: 'Test' }));
    const state = window.financeMock = {
      balance: 137.25, earned: 61.25, connected: false, ready: false, invalid: false,
      confirmations: 0, links: 0, requested: [], setups: [], withdrawals: [], confirmationsSent: [],
      lostResponse: false, retry: false, destroyed: 0, unexpected: 0,
    };
    window.DesktopBridge = {
      async invoke(method, payload) {
        if (method === 'app:getVersion') return { version: '42.0.0.0' };
        if (method === 'OpenStripeConnect') {
          if (payload.url !== 'https://connect.stripe.com/setup/test') { state.unexpected++; return false; }
          state.links++;
          return true;
        }
        return null;
      },
      on() {}, off() {}, emit() {}, getDeviceIdentifier: async () => null,
    };
    window.syntheticStripe = (key) => {
      if (key !== 'pk_test_local_fake') throw new Error('Expected the synthetic build');
      return {
        elements: () => ({
          create(type) {
            if (type !== 'card') throw new Error('Only the card component is expected');
            let input;
            const handlers = {};
            return {
              on(event, handler) { handlers[event] = handler; },
              mount(container) {
                input = document.createElement('input');
                input.setAttribute('aria-label', 'Mock card');
                input.placeholder = 'Synthetic card';
                input.addEventListener('input', () => handlers.change({ complete: input.value === 'ok' }));
                container.appendChild(input);
              },
              destroy() { if (input) input.remove(); state.destroyed++; },
            };
          },
        }),
        async confirmCardPayment(secret, params) {
          if (secret !== 'mock-confirmation' || !params.payment_method.card) throw new Error('Unexpected confirmation');
          state.confirmations++;
          return {};
        },
      };
    };
    const previous = window.fetch;
    window.fetch = async (target, options) => {
      const url = new URL(target instanceof Request ? target.url : target, location.href);
      if (url.origin !== location.origin || !url.pathname.startsWith('/api/finance/')) return previous(target, options);
      const body = options.body ? JSON.parse(options.body) : undefined;
      if (options.headers.Authorization !== 'Bearer synthetic') return Response.json({}, { status: 403 });
      switch (url.pathname.slice('/api/finance/'.length)) {
        case 'summary':
          return Response.json({
            balance: state.balance, withdrawableBalance: state.earned, minimumSettlementUsd: 30,
            creditsLast24Hours: 9.5, debitsLast24Hours: 2, nextPayout: null,
            userInfo: { country: null, hasConnectedAccount: state.connected },
            ledgerEntries: [{
              entryId: '4bf86f1d-7fb7-43cb-9f4f-4f4f353540cc', source: 'escrow', kind: 'Credit', amount: 9.5,
              title: 'Compute earnings', detail: 'Task 7e42e472e09840609e1f6cfca02f563d', occurredAtUtc: '2026-01-02T00:00:00Z',
            }],
          });
        case 'topup':
          if (options.headers['X-InfiniteGPU-Stripe-Mode'] !== 'test') throw new Error('Stripe mode missing');
          if (state.differentMode) return Response.json({
            code: 'stripe_mode_unavailable', error: 'Checkout mode mismatch',
          }, { status: 503 });
          state.requested.push(body);
          if (state.retry) {
            if (state.confirmationsSent[0] !== body.requestId) throw new Error('Duplicate payment attempt');
            return Response.json({ paymentId: body.requestId, status: 'Paid' });
          }
          return Response.json({ paymentId: body.requestId, status: 'RequiresConfirmation', clientSecret: 'mock-confirmation' });
        case 'connect':
          state.setups.push(body);
          if (!state.invalid) state.connected = true;
          return Response.json(state.ready ? { ready: true } :
            { ready: false, url: state.invalid ? 'https://connect.stripe.com@not-stripe.invalid/setup' : 'https://connect.stripe.com/setup/test' });
        case 'settlement':
          state.withdrawals.push(body);
          state.earned -= body.amount;
          state.balance -= body.amount;
          return Response.json({ settlementId: body.requestId, status: 'Completed' });
        default: {
          const match = url.pathname.match(/^\/api\/finance\/topup\/([0-9a-f-]+)\/confirm$/);
          if (!match || body) { state.unexpected++; return Response.json({}, { status: 400 }); }
          state.confirmationsSent.push(match[1]);
          state.balance += state.requested.at(-1).amount;
          if (state.lostResponse) {
            state.retry = true;
            throw new Error('Simulated lost reply after crediting');
          }
          return Response.json({ paymentId: match[1], status: 'Paid' });
        }
      }
    };
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(local + '/finance');
  await page.getByRole('button', { name: 'Top Up', exact: true }).waitFor({ timeout: 5000 });
}
