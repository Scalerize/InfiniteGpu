namespace InfiniteGPU.Mobile.Bridge;

internal sealed partial class LocalClient
{
    // Runs before Vite's deferred modules. No eval, host objects or native file paths.
    private const string Bootstrap = """
        (() => {
          "use strict";
          if (window !== window.top || location.origin !== "https://appassets.androidplatform.net") return;
          function themeMode() {
            try {
              const mode = JSON.parse(localStorage.getItem("theme-storage"))?.state?.mode;
              return mode === "light" || mode === "dark" ? mode : "system";
            } catch { return "system"; }
          }
          const initialTheme = themeMode();
          if (initialTheme !== "system") document.documentElement.classList.add(initialTheme);
          const documentId = "__DOCUMENT_ID__";
          const port = window.InfiniteGpuHost;
          // Some Android keyboards commit text directly through InputConnection, without a KeyEvent.
          const activity = window.InfiniteGpuActivity;
          if (activity) {
            const interact = event => { if (event.isTrusted) activity.postMessage(documentId); };
            for (const type of ["input", "pointerdown", "keydown"])
              window.addEventListener(type, interact, { capture: true, passive: true });
          }
          const calls = new Map(), events = new Map();
          let sequence = 0;
          function send(type, name, payload, requestId) {
            if (!port) throw new Error("Android System WebView needs an update.");
            const message = JSON.stringify({ version: 1, type, name, requestId, documentId, payload: payload ?? null });
            if (new TextEncoder().encode(message).byteLength > 131072) throw new Error("Message too large.");
            port.postMessage(message);
          }
          function invoke(name, payload) {
            return new Promise((resolve, reject) => {
              if (calls.size >= 32) return reject(new Error("Too many pending requests."));
              const requestId = String(++sequence);
              const timeout = setTimeout(() => {
                if (calls.delete(requestId)) reject(new Error("The mobile action timed out."));
              }, 120000);
              calls.set(requestId, { resolve, reject, timeout });
              try { send("method", name, payload, requestId); }
              catch (error) {
                clearTimeout(timeout);
                calls.delete(requestId);
                reject(error);
              }
            });
          }
          if (port) port.onmessage = event => {
            const message = JSON.parse(event.data);
            if (message.documentId !== documentId) return;
            if (message.type === "event") {
              events.get(message.name)?.forEach(listener => listener(message.payload));
              return;
            }
            if (message.type !== "response") return;
            const call = calls.get(message.requestId);
            if (!call) return;
            clearTimeout(call.timeout);
            calls.delete(message.requestId);
            if (message.errorCode) call.reject(new Error("Mobile action unavailable.", { cause: message.errorCode }));
            else call.resolve(message.payload);
          };
          Object.defineProperty(window, "DesktopBridge", { value: Object.freeze({
            apiOrigin: __API_ORIGIN__,
            invoke,
            emit(name, payload) {
              if (name === "app:changeTheme") payload = { isDark: payload.isDark, followSystem: themeMode() === "system" };
              send("event", name, payload, String(++sequence));
            },
            on(name, listener) {
              if (!events.has(name)) events.set(name, new Set());
              events.get(name).add(listener);
            },
            off(name, listener) { events.get(name)?.delete(listener); },
            async getDeviceIdentifier() { return (await invoke("device:getIdentifier"))?.identifier ?? null; }
          }) });
          window.addEventListener("pagehide", () => {
            calls.forEach(call => {
              clearTimeout(call.timeout);
              call.reject(new DOMException("Page closed.", "AbortError"));
            });
            calls.clear();
          });

          if (__OFFLINE__) {
            // The unconnected development preview must never ask for credentials.
            window.addEventListener("submit", event => event.preventDefault(), true);
            document.addEventListener("DOMContentLoaded", () => {
              const disableLogin = () => {
                for (const form of document.forms) {
                  if (form.inert) continue;
                  form.inert = true;
                  for (const field of form.elements) field.disabled = true;
                  const message = document.createElement("p");
                  message.setAttribute("role", "status");
                  message.textContent = "Offline preview. Sign-in is unavailable in this build.";
                  message.style.cssText = "font-size:14px;line-height:1.5;margin:12px 0";
                  form.before(message);
                }
              };
              new MutationObserver(disableLogin).observe(document.body, { childList: true, subtree: true });
              disableLogin();
            });
          }
        })();
        """;
}
