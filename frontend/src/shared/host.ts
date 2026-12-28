import { acceptsMethod, bridgeVersion, type BridgeAdvert } from "./bridgeContract.ts";
import { isVersion } from "./desktopVersion.ts";

export type Platform =
  | { deviceKind: "desktop"; operatingSystem: "windows" }
  | { deviceKind: "phone"; operatingSystem: "android" | "ios" };

export interface HostVersion extends BridgeAdvert {
  bridgeVersion?: number;
  version?: string;
  pythonDelegationVersion?: number;
  deviceKind?: string;
  operatingSystem?: string;
}

const windows: Platform = { deviceKind: "desktop", operatingSystem: "windows" };

export function platformOf(value: HostVersion): Platform | undefined {
  const { deviceKind, operatingSystem } = value;
  if (deviceKind === "phone" && (operatingSystem === "android" || operatingSystem === "ios"))
    return { deviceKind, operatingSystem };
  if (deviceKind === "desktop" && operatingSystem === "windows") return windows;
  return undefined;
}

// A narrow desktop window retains all desktop features.
function capabilities(platform: Platform, version?: HostVersion) {
  const mobile = platform.deviceKind === "phone";
  const pythonDelegation = !mobile && version?.pythonDelegationVersion === 2;
  return Object.freeze({
    acceptsMethod: acceptsMethod(mobile, pythonDelegation, version),
    pythonDelegation,
    ...platform, mobile, canCreate: !mobile, localPython: !mobile, desktopUpdates: !mobile,
    currentDevice: mobile ? "This phone" : "This PC",
    currentDeviceInline: mobile ? "this phone" : "this PC",
  });
}

// The browser preview uses the desktop layout. A native host must identify its platform before rendering.
export let host = capabilities(windows);

export function configureHost(version: HostVersion | null) {
  const platform = version && platformOf(version);
  const methods = version?.bridgeMethods;
  if (!platform || version?.bridgeVersion !== bridgeVersion || !isVersion(version.version) ||
      (methods !== undefined && (!Array.isArray(methods) || methods.length > 128 ||
        methods.some(name => typeof name !== "string" || !name || name.length > 128))))
    throw new Error("Unsupported host contract");
  host = capabilities(platform, version);
}

export function requireCreation() {
  if (!host.canCreate) throw new Error("Open InfiniteGPU on your computer to create a request, template or studio.");
}
