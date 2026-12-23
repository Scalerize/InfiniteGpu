// Optional cookie consent. Keep the download independent of storage and network failures.
(() => {
  const key = "ig.adChoice.v1";
  const api = "https://api.infinite-gpu.scalerize.fr/api/acquisition/";
  const fields = ["gclid", "gbraid", "wbraid", "utm_campaign", "utm_source", "utm_medium", "utm_content",
    "utm_term", "campaignid", "adgroupid", "creative", "matchtype", "network", "device", "loc_physical_ms", "variant"];
  const query = new URLSearchParams(location.search);
  const tagged = ["gclid", "gbraid", "wbraid"].some(name => /^[a-z0-9._~-]{1,256}$/i.test(query.get(name) || "")) ||
    /^(cpc|ppc|paidsearch)$/i.test(query.get("utm_medium") || "") ||
    (/^\d+$/.test(query.get("campaignid") || "") && /^\d+$/.test(query.get("creative") || ""));
  const read = () => {
    try {
      const choice = JSON.parse(localStorage.getItem(key));
      if (choice?.until > Date.now() && typeof choice.accepted === "boolean") return choice;
      if (choice) localStorage.removeItem(key);
    } catch { /* Storage is optional. */ }
    return {};
  };
  const id = () => crypto.randomUUID().replaceAll("-", "");
  const post = (route, body) => fetch(api + route, {
    method: "POST", credentials: "omit", redirect: "error", referrerPolicy: "no-referrer",
    headers: { "Content-Type": "application/json" }, body: JSON.stringify(body), keepalive: true,
    signal: AbortSignal.timeout(8000)
  }).catch(() => null);
  let recorded = false;
  let pending = Promise.resolve();
  const consent = (mode, allowed) => {
    window.dataLayer ||= [];
    function gtag() { window.dataLayer.push(arguments); }
    gtag("consent", mode, {
      ad_storage: allowed ? "granted" : "denied", ad_user_data: allowed ? "granted" : "denied",
      ad_personalization: "denied", analytics_storage: allowed ? "granted" : "denied"
    });
  };
  consent("default", false);
  const panel = document.createElement("aside");
  panel.hidden = true;
  panel.className = "public ad-choice";
  panel.setAttribute("aria-label", "Cookie preferences");
  panel.innerHTML = `
    <p>Optional cookies measure site visits and link ad clicks to app signups and activity.
      <a href="/privacy-policy.html#cookies" target="_blank" rel="noopener noreferrer">Privacy details</a></p>
    <div class="w-flex">
      <button class="button w-line" type="button" data-deny>Decline</button>
      <button class="button w-line" type="button" data-allow>Accept</button>
    </div>
    <p role="status"></p>`;
  document.body.append(panel);
  const status = panel.querySelector("[role=status]");
  const settings = document.querySelector("[data-choice]");
  const show = () => { panel.hidden = false; };
  const hide = () => {
    if (panel.contains(document.activeElement)) settings?.focus({ preventScroll: true });
    panel.hidden = true;
  };
  settings?.addEventListener("click", () => {
    show();
    panel.querySelector("[data-deny]").focus({ preventScroll: true });
  });
  document.addEventListener("keydown", event => {
    if (event.key === "Escape" && !panel.hidden) hide();
  });
  function startClarity() {
    // Limit session replay to clean, organic home visits. Never expose click IDs or pairing codes.
    if (location.search || !["/", "/index.html"].includes(location.pathname) || window.clarity ||
        !["www.infinite-gpu.scalerize.fr", "infinite-gpu.scalerize.fr"].includes(location.hostname)) return;
    window.clarity = function () { (window.clarity.q ||= []).push(arguments); };
    window.clarity("consentv2", { ad_Storage: "denied", analytics_Storage: "granted" });
    const tag = document.createElement("script");
    tag.async = true;
    tag.src = "https://www.clarity.ms/tag/tofcolurjg";
    document.head.appendChild(tag);
  }
  function stopClarity() {
    if (!window.clarity) return;
    window.clarity("consentv2", { ad_Storage: "denied", analytics_Storage: "denied" });
    location.reload();
  }
  function apply(choice) {
    if (choice.accepted && tagged && !choice.browser) choice.browser = id();
    try { localStorage.setItem(key, JSON.stringify(choice)); }
    catch {
      status.textContent = "Storage is unavailable. Optional cookies are off.";
      hide();
      return;
    }
    hide();
    consent("update", choice.accepted);
    if (!choice.accepted) {
      recorded = false;
      stopClarity();
      return;
    }
    if (!choice.browser) startClarity();
    if (!tagged || recorded) return;
    recorded = true;
    const parameters = Object.fromEntries(fields.filter(k => query.has(k)).map(k => [k, query.get(k)]));
    pending = post("visit", { browser: choice.browser, consent: true, page: location.pathname, parameters });
  }
  async function choose(accepted) {
    const previous = read();
    const choice = { accepted, until: Date.now() + 90 * 86400000 };
    status.textContent = "";
    if (accepted) choice.browser = previous.browser;
    else choice.erase = previous.browser || previous.erase;
    apply(choice);
    if (choice.erase) {
      await pending;
      const deleted = await post("forget", { browser: choice.erase });
      if (read().erase !== choice.erase) return;
      if (!deleted?.ok) {
        status.textContent = "Measurement is off. Deletion failed. Choose Decline again to retry.";
        show();
        return;
      }
      delete choice.erase;
      try { localStorage.setItem(key, JSON.stringify(choice)); }
      catch { /* The previous denial was already saved. */ }
    }
  }
  panel.querySelector("[data-allow]").onclick = () => choose(true);
  panel.querySelector("[data-deny]").onclick = () => choose(false);
  // Reference and legal pages only open preferences on demand.
  if (document.currentScript?.hasAttribute("data-settings-only")) return;
  const stored = read();
  if (!stored.until) show();
  else if (stored.accepted) apply(stored);
  window.addEventListener("storage", event => {
    if (event.key && event.key !== key) return;
    const choice = read();
    hide();
    consent("update", choice.accepted);
    if (!choice.accepted || choice.browser) stopClarity();
  });

  async function recordDownload(browser, code) {
    await pending;
    // A previous page's keepalive visit may still be reaching the API after navigation.
    for (const delay of [0, 500, 1500]) {
      if (delay) await new Promise(resolve => setTimeout(resolve, delay));
      const current = read();
      if (!current.accepted || current.browser !== browser) return;
      const result = await post("download", { browser, code });
      if (result?.status !== 404) return;
    }
  }
  document.querySelector('a[itemprop="downloadUrl"]')?.addEventListener("click", event => {
    const anchor = event.currentTarget;
    anchor.removeAttribute("download");
    const { accepted, browser } = read();
    if (!accepted || !browser || window.clarity || event.defaultPrevented || anchor.origin !== location.origin) return;
    const file = anchor.pathname.split("/").pop();
    if (!/^InfiniteGPU\.Desktop-\d+(?:\.\d+){3}-x64\.msi$/.test(file)) return;
    // Set the suggested filename synchronously. The URL and installer bytes stay unchanged.
    const code = id();
    anchor.download = file.replace(/\.msi$/, "-" + code + ".msi");
    setTimeout(() => anchor.removeAttribute("download"), 0);
    void recordDownload(browser, code);
  });
})();
