import { apiRequest } from "../../shared/utils/apiClient";
import { getAuthUser } from "./stores/authStore";

export function validCode(value: string) {
  return /^[a-fA-F0-9]{32}$/.test(value) ? value : undefined;
}

export function recordLaunch(code: string) {
  void apiRequest<void>("/api/acquisition/launch", {
    method: "POST", authenticated: false, body: { code },
  }).catch(() => { /* An optional report must never block registration. */ });
}

// Keep only a temporary flag for the first successful activation on this PC.
// The API checks the actual consent, expiry and account binding on each event.
const sharingKey = (id: string) => "infinitegpu.measureSharing." + id;

export function allowFirstSharing(id: string) {
  try { localStorage.setItem(sharingKey(id), String(Date.now() + 90 * 86400000)); }
  catch { /* No storage, no report. */ }
}

export async function recordFirstSharing(id: string) {
  if (getAuthUser()?.id !== id) return;
  const key = sharingKey(id);
  try {
    const expires = localStorage.getItem(key);
    if (!expires) return;
    if (Number(expires) > Date.now())
      await apiRequest<void>("/api/acquisition/sharing", { method: "POST" });
    localStorage.removeItem(key);
  } catch { /* A later successful activation may retry. */ }
}
