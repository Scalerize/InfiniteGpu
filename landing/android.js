// The static Windows links work without JavaScript and while a release is unavailable.
(() => {
  const android = navigator.userAgentData?.platform === "Android" || /\bAndroid\b/i.test(navigator.userAgent);
  if (!android) return;
  const windows = document.querySelector('a[itemprop="downloadUrl"][href$=".msi"]');
  const note = document.getElementById("windows-installer-note");
  if (!windows || !note) return;

  const channel = "/releases/stable/";
  const manifest = channel + "android.json";

  function valid(release) {
    if (!release || release.channel !== "stable" || typeof release.version !== "string" ||
        !/^(?:0|[1-9]\d{0,4})(?:\.(?:0|[1-9]\d{0,4})){3}$/.test(release.version) ||
        release.version.split(".").some(part => Number(part) > 65535)) return false;
    return release.fileName === "InfiniteGPU.Android-" + release.version + ".apk" &&
      typeof release.sha256 === "string" && /^[0-9a-f]{64}$/i.test(release.sha256) &&
      Number.isSafeInteger(release.size) && release.size > 0;
  }

  function show(release) {
    const link = document.createElement("a");
    link.className = "button w-primary";
    link.setAttribute("aria-describedby", "android-installer-note");
    link.setAttribute("itemprop", "downloadUrl");
    link.href = channel + release.fileName;
    link.download = release.fileName;
    link.textContent = "Download for Android";

    const details = document.createElement("a");
    details.href = manifest;
    details.textContent = "Release details";
    const hint = document.createElement("p");
    hint.className = "w-small";
    hint.id = "android-installer-note";
    const size = Math.max(0.1, Math.round(release.size / (1024 * 1024) * 10) / 10);
    hint.append("APK · " + size + " MiB · ", details);

    // Keep the original MSI element and its consent-aware download listener.
    windows.before(link);
    windows.removeAttribute("itemprop");
    windows.removeAttribute("aria-describedby");
    windows.removeAttribute("class");
    windows.textContent = "Download for Windows";
    note.prepend(windows, " · ");
    note.before(hint);

    for (const element of document.querySelectorAll("[data-android-copy]"))
      element.textContent = element.dataset.androidCopy;

    const provider = document.getElementById("provider-pitch");
    const requester = document.getElementById("requester-pitch");
    if (provider) {
      document.querySelector(".w-lead h1").textContent = "Put your phone to work.";
      provider.textContent = provider.textContent.replace("your PC", "your phone");
    }
    if (requester) {
      document.querySelector(".w-lead h1").textContent = "Take Studio with you.";
      requester.textContent = "Continue a conversation or check the results of a run from your phone.";
    }
    const title = document.getElementById("download-title");
    if (title) {
      title.lastChild.textContent = " for Android";
      document.querySelector('#download [itemprop="description"]').textContent =
        "Continue a conversation in Studio and check results from your phone.";
      document.querySelector('#download [itemprop="operatingSystem"]').textContent = "Android";
      document.querySelector('#download [itemprop="softwareVersion"]').textContent = release.version;
      const appName = document.getElementById("w-appname");
      if (appName) {
        appName.textContent = "Get the Android app";
        appName.parentElement.querySelector("svg")?.remove();
      }
    } else {
      const windowsOS = note.querySelector('[itemprop="operatingSystem"]');
      if (windowsOS) {
        windowsOS.removeAttribute("itemprop");
        windowsOS.textContent = "x64";
      }
      const os = document.createElement("span");
      os.setAttribute("itemprop", "operatingSystem");
      os.textContent = "Android";
      hint.prepend(os, " " + release.version + " · ");
    }
  }

  async function check() {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 5000);
    try {
      const response = await fetch(manifest, {
        signal: controller.signal, credentials: "omit", redirect: "error", cache: "no-store",
        referrerPolicy: "no-referrer", mode: "same-origin",
      });
      if (response.status !== 200 || Number(response.headers.get("content-length")) > 4096) return;
      const data = await response.text();
      if (data.length > 4096) return;
      const release = JSON.parse(data);
      if (valid(release)) show(release);
    } catch {
      // The Windows fallback must also work offline and during publication.
    } finally {
      clearTimeout(timeout);
    }
  }

  void check();
})();
