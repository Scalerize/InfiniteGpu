export function isVersion(value: unknown): value is string {
  return typeof value === "string" && /^\d{1,5}(?:\.\d{1,5}){1,3}$/.test(value);
}

export function newerThan(installed: string, version: string) {
  const left = installed.split(".").map(Number);
  const right = version.split(".").map(Number);
  for (let i = 0; i < 4; i++) {
    const difference = (right[i] ?? 0) - (left[i] ?? 0);
    if (difference) return difference > 0;
  }
  return false;
}
