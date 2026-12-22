const dollars = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", maximumFractionDigits: 12 });

export function taskCost(amount?: number | null) {
  return typeof amount === "number" && Number.isFinite(amount) ? dollars.format(amount) : "—";
}

export function formatDuration(seconds?: number | null) {
  if (typeof seconds !== "number" || !Number.isFinite(seconds) || seconds < 0) return "—";
  if (seconds > 0 && seconds < 0.001) return "<1 ms";
  if (seconds > 0 && seconds < 1) return `${Math.round(seconds * 1000)} ms`;
  const total = Math.floor(seconds);
  const hours = Math.floor(total / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const remainder = total % 60;
  if (hours) return `${hours}h ${minutes.toString().padStart(2, "0")}m`;
  if (minutes) return `${minutes}m ${remainder.toString().padStart(2, "0")}s`;
  return `${total}s`;
}
