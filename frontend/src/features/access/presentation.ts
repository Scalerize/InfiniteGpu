import type { KeyInfo, ModelField } from "./contracts";
import { formatBytes } from "../../shared/utils/formatBytes";

export function fieldDescription(field: ModelField) {
  return [field.kind, field.dataType, field.shape?.length && field.shape.map(n => n > 0 ? n : "?").join(" × "),
    field.format, field.maxBytes && `up to ${formatBytes(field.maxBytes)}`].filter(Boolean).join(" · ");
}

export const panel = "min-w-0 overflow-hidden rounded-xl border border-slate-200 bg-white text-slate-700 shadow-sm dark:border-slate-700 dark:bg-slate-900 dark:text-slate-200";
export const card = "min-w-0 border-b border-slate-100 p-4 last:border-b-0 sm:p-5 dark:border-slate-800";
export const rowHeading = "font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100";
export const iconAction = "inline-flex items-center gap-1.5 rounded-lg px-2.5 py-2 text-xs font-medium text-slate-700 transition hover:bg-slate-100 focus-visible:outline-indigo-500 dark:text-slate-200 dark:hover:bg-slate-800";
export const actions = "flex flex-wrap items-center gap-x-1 gap-y-2";

export function utc(iso: string) {
  return new Date(/(?:Z|[+-]\d\d:\d\d)$/i.test(iso) ? iso : iso + "Z");
}

const format = new Intl.DateTimeFormat(undefined, { year: "numeric", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
export const shortDate = (iso: string) => format.format(utc(iso));
export function keyState(item: KeyInfo) {
  if (!item.isActive) return "Revoked";
  return item.expiresAtUtc && utc(item.expiresAtUtc).getTime() <= Date.now() ? "Expired" : "Active";
}
export const canUse = (item: KeyInfo) => keyState(item) === "Active";
export const keyLabel = (item: KeyInfo) => `${item.name || "Existing key"} · ${item.prefix || item.id.slice(0, 8)}…`;
export const money = (usd: string) => "$" + usd;
