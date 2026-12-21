const units = ["B", "KiB", "MiB", "GiB", "TiB"];
const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });

export function formatBytes(value: number) {
  const bytes = Number.isFinite(value) ? Math.max(0, value) : 0;
  let unit = 0;
  while (unit < units.length - 1 && bytes >= 1024 ** (unit + 1)) unit++;
  return `${number.format(bytes / 1024 ** unit)} ${units[unit]}`;
}
