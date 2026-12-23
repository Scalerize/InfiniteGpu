for (const pick of document.querySelectorAll("[data-pc]")) {
  pick.addEventListener("click", () => {
    for (const button of document.querySelectorAll("[data-pc]"))
      button.setAttribute("aria-pressed", String(button === pick));
    for (const chip of document.querySelectorAll("[data-slab]"))
      chip.dataset.on = String(chip.dataset.slab === pick.dataset.pc);
  });
}

async function readRates() {
  try {
    const response = await fetch("https://api.infinite-gpu.scalerize.fr/api/pricing", {
      credentials: "omit", redirect: "error", referrerPolicy: "no-referrer", signal: AbortSignal.timeout(8000)
    });
    if (!response.ok) return;
    const rates = await response.json();
    const prices = [
      ["input-price", rates.inputPerMillion], ["output-price", rates.outputPerMillion],
      ["cpu-price", rates.cpuPerThousand], ["gpu-price", rates.gpuPerThousand]
    ];
    if (typeof rates.version !== "string" ||
      !prices.every(([, value]) => /^\d+(\.\d{1,12})?$/.test(value) && Number.isFinite(+value) && +value > 0)) return;
    const pitch = document.getElementById("provider-pitch");
    if (pitch) {
      if (rates.payoutMode === "live") pitch.textContent = "Earn money when your PC completes AI tasks. Work and earnings vary.";
      if (rates.payoutMode === "test") pitch.textContent = "Test mode only. Credits have no cash value.";
      return;
    }
    const usd = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", maximumFractionDigits: 12 });
    for (const [id, value] of prices) document.getElementById(id).textContent = usd.format(+value);
    document.getElementById("rates-status").textContent =
      "USD · Reference workloads · Rate card " + rates.version + ". Check the quote for your model.";
    if (!document.getElementById("payout-status")) return;
    if (rates.payoutMode === "test")
      document.getElementById("payout-status").textContent = "Payments are in test mode. Test credits have no cash value.";
    if (rates.payoutMode === "live") {
      document.getElementById("providers-title").textContent = "Earn money by sharing your PC.";
      document.getElementById("payout-status").textContent = "Withdraw eligible earnings from your wallet.";
    }
  } catch {
    // Unavailable rates must never be shown as free or replaced with stale amounts.
  }
}

void readRates();
