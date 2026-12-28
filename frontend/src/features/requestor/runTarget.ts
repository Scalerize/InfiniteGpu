export type RunTarget = "personal" | "mixed" | "network";

// A personal request never retries on a public endpoint, even with an older server.
export const runBase = { personal: "/api/personal", mixed: "/api/mixed", network: "/api" } as const;

export function validMaximum(target: RunTarget, amount: unknown): amount is string {
  return typeof amount === "string" && /^[0-9]+(?:\.[0-9]{1,12})?$/.test(amount) &&
    Number.isFinite(+amount) && (target === "personal" ? +amount === 0 : +amount > 0);
}
