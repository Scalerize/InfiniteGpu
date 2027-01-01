// The contract tests compare this table with the native catalog and Windows registrations.
export const bridgeVersion = 1;
export const bridgeMethods = {
  "app:getVersion": "common",
  "auth:setToken": "common",
  "auth:getSession": "mobile",
  "tools:list": "tools",
  "tools:manage": "tools",
  "tools:search": "tools",
  "tools:run": "tools",
  "tools:cancel": "tools",
  "device:getIdentifier": "common",
  "hardware:getMetrics": "advertised",
  "provider:getSharing": "advertised",
  "provider:setSharing": "advertised",
  "runtime:getState": "common",
  OpenStripeConnect: "advertised",
  "runtime:parseOnnxModel": "modelEditing",
  "runtime:importOnnx": "modelEditing",
  "runtime:importMediaGraph": "modelEditing",
  "runtime:decodeText": "textDecoding",
  "runtime:prepareTraining": "windows",
  "runtime:prepareHubTraining": "windows",
  "runtime:prepareModuleTraining": "windows",
  "runtime:localModule": "windows",
  "runtime:preparePython": "desktopPython",
  "runtime:quotePython": "desktopPython",
  "runtime:startPython": "desktopPython",
  "runtime:cancelPython": "desktopPython",
  "runtime:pythonSessions": "desktopPython",
  "runtime:savePythonResults": "desktopPython",
  "files:save": "files",
  "files:cancel": "files",
  "updates:status": "windows",
  "updates:start": "windows",
  "updates:cancel": "windows",
  "updates:open": "windows",
} as const;

export const webEvents = ["frontend:ready", "frontend:requestRuntimeState", "runtime:cancelImport",
  "error:retry", "error:close", "app:changeTheme"] as const;
export const mobileEvents = ["desktop:runtimeState", "app:resume", "files:progress"] as const;
export const nativeEvents = [...mobileEvents, "updates:progress", "runtime:pythonProgress"] as const;

// The native script sets an immutable origin before any ES modules run. Never infer it from navigation.
export function mobileApiOrigin(value: unknown): string {
  if (value === null) return "";
  if (value === "https://api.infinite-gpu.scalerize.fr") return value;
  if (typeof value === "string" && value.length <= 261 &&
      /^https:\/\/(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+test$/.test(value) &&
      new URL(value).origin === value) return value;
  throw new Error("Unsupported mobile API origin");
}

export interface BridgeAdvert {
  bridgeMethods?: readonly string[];
  nativeFileSave?: boolean;
}

export function acceptsMethod(mobile: boolean, delegated: boolean, advert?: BridgeAdvert) {
  const announced = new Set(advert?.bridgeMethods);
  return (name: string) => {
    const access = Object.hasOwn(bridgeMethods, name) ? bridgeMethods[name as keyof typeof bridgeMethods] : undefined;
    if (access === "tools") return announced.has(name);
    if (!mobile) return !!access && access !== "mobile" && (access !== "desktopPython" || delegated);
    switch (access) {
      case "common":
      case "mobile":
        return true;
      case "files":
        return advert?.nativeFileSave === true;
      case "advertised":
      case "modelEditing":
      case "textDecoding":
        return announced.has(name);
      default:
        return false;
    }
  };
}
