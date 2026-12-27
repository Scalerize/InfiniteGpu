import { isVersion } from "./desktopVersion.ts";

export type Platform =
  | { deviceKind: "desktop"; operatingSystem: "windows" }
  | { deviceKind: "phone"; operatingSystem: "android" | "ios" };

export interface HostVersion {
  bridgeVersion?: number;
  version?: string;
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
function capabilities(platform: Platform) {
  const mobile = platform.deviceKind === "phone";
  return Object.freeze({
    ...platform, mobile, canCreate: !mobile, localPython: !mobile, desktopUpdates: !mobile,
    currentDevice: mobile ? "This phone" : "This PC",
    currentDeviceInline: mobile ? "this phone" : "this PC",
  });
}

// Pre-v2 Windows shells have no platform metadata. Only configure once before rendering.
export let host = capabilities(windows);

export function configureHost(version: HostVersion | null) {
  const legacy = version?.bridgeVersion === undefined && version?.deviceKind === undefined &&
    version?.operatingSystem === undefined;
  if (legacy) return;
  const platform = version && platformOf(version);
  if (!platform || version?.bridgeVersion !== 1 || !isVersion(version.version))
    throw new Error("Unsupported host contract");
  host = capabilities(platform);
}

export function requireCreation() {
  if (!host.canCreate) throw new Error("Open InfiniteGPU on your computer to create a request, template or studio.");
}
