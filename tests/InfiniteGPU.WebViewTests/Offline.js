(() => {
  // Synthetic identity in the disposable WebView2 profile only. No account endpoint is contacted.
  localStorage.setItem("infinitegpu.auth.user", JSON.stringify({
    id: "selector-fixture", role: "Provider", userName: "Casey", firstName: "Casey", lastName: "Martin"
  }));
  localStorage.setItem("infinitegpu.auth.token", "offline-selector");

  // SignalR expects a JSON handshake and acknowledgements. Never construct a real socket.
  window.WebSocket = class {
    static CONNECTING = 0; static OPEN = 1; static CLOSING = 2; static CLOSED = 3;
    readyState = 0;
    constructor(address) {
      if (new URL(address).pathname !== "/taskhub") throw new Error("Unexpected WebSocket");
      queueMicrotask(() => { this.readyState = 1; this.onopen?.(new Event("open")); });
    }
    send(data) {
      for (const payload of String(data).split("\x1e").filter(Boolean)) {
        const { protocol, invocationId } = JSON.parse(payload);
        if (!protocol && !invocationId) continue;
        const body = protocol ? {} : { type: 3, invocationId, result: null };
        queueMicrotask(() => this.onmessage?.(new MessageEvent("message", { data: JSON.stringify(body) + "\x1e" })));
      }
    }
    close() { this.readyState = 3; this.onclose?.(new CloseEvent("close", { wasClean: true, code: 1000 })); }
  };

  // Observe the browser rejecting an outstanding fetch. The response itself comes from WebResourceRequested.
  const fetch = window.fetch.bind(window);
  window.fetch = async (target, options) => {
    try { return await fetch(target, options); }
    catch (error) {
      if (new URL(target, location.href).pathname === "/api/models/inspect" && options?.signal?.aborted)
        window.chrome.webview.postMessage({ type: "fixture", name: "inspectAborted" });
      throw error;
    }
  };
  for (const event of ["error", "unhandledrejection"])
    window.addEventListener(event, () => window.chrome.webview.postMessage({ type: "fixture", name: "scriptError" }));
})();
