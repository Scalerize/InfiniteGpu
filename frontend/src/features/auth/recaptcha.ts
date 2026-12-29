import { queryOptions } from "@tanstack/react-query";
import { API_BASE_URL, apiRequest } from "../../shared/utils/apiClient";
import { appQueryClient } from "../../shared/providers/queryClient";
import { host } from "../../shared/host";

const path = "/api/auth/recaptcha";
const failure = () => new Error("The security check is unavailable. Please try again.");
type Action = "login" | "register";

const recaptchaStatus = queryOptions({
  queryKey: ["auth", "recaptcha"],
  retry: false,
  staleTime: 30_000,
  queryFn: async () => {
    try {
      const result = await apiRequest<{ enabled: boolean }>(path, {
        authenticated: false, signal: AbortSignal.timeout(6000),
      });
      if (typeof result?.enabled !== "boolean") throw failure();
      return result.enabled;
    } catch { throw failure(); }
  },
});

// A separate origin keeps third-party scripts away from the password, app storage and
// privileged native bridge. Only the short-lived port can deliver the current result.
function execute(action: Action): Promise<string> {
  const url = new URL(API_BASE_URL + path + "/frame", location.href);
  if (url.origin === location.origin || url.protocol !== "https:" &&
      !["localhost", "127.0.0.1", "[::1]"].includes(url.hostname)) throw failure();
  return new Promise((resolve, reject) => {
    const frame = document.createElement("iframe");
    const channel = new MessageChannel();
    // Android's native request policy closes the challenge after 12 seconds.
    const timeout = window.setTimeout(() => finish(null), host.mobile ? 12_000 : 30_000);
    let active = true;
    function finish(value: unknown) {
      if (!active) return;
      active = false;
      window.clearTimeout(timeout);
      window.removeEventListener("pagehide", cancel);
      frame.remove();
      channel.port1.close();
      channel.port2.close();
      if (typeof value === "string" && /^[!-~]{1,8192}$/.test(value) && !value.includes(",")) resolve(value);
      else reject(failure());
    }
    function cancel() { finish(null); }
    window.addEventListener("pagehide", cancel);
    channel.port1.onmessage = event => finish(event.data);
    channel.port1.onmessageerror = cancel;
    // Keep a layout box in WebView2 so it doesn't throttle a hidden cross-origin frame.
    if (host.mobile) frame.hidden = true;
    else frame.style.cssText = "position:fixed;top:0;left:0;width:1px;height:1px;border:0;opacity:0;pointer-events:none";
    frame.setAttribute("aria-hidden", "true");
    frame.inert = true;
    frame.tabIndex = -1;
    frame.title = "Security check";
    frame.referrerPolicy = "no-referrer";
    frame.sandbox.add("allow-scripts", "allow-same-origin");
    frame.onerror = cancel;
    frame.onload = () => {
      if (!active) return;
      frame.onload = null;
      try { frame.contentWindow?.postMessage(action, url.origin, [channel.port2]); }
      catch { cancel(); }
    };
    frame.src = url.href;
    document.body.appendChild(frame);
  });
}

export async function recaptchaHeaders(action: Action): Promise<Record<string, string>> {
  if (!await appQueryClient.fetchQuery(recaptchaStatus)) return {};
  return { "X-InfiniteGPU-Recaptcha": await execute(action) };
}
