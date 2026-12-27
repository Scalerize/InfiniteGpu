import { Monitor, Smartphone } from "lucide-react";
import type { Platform } from "../../../shared/host";

const osNames = { windows: "Windows", android: "Android", ios: "iOS" } as const;

export function DeviceIcon({ platform, size = 18 }: { platform: Platform; size?: number }) {
  const Icon = platform.deviceKind === "phone" ? Smartphone : Monitor;
  return <Icon size={size} aria-hidden className="shrink-0" />;
}

export function deviceDescription(platform: Platform) {
  return osNames[platform.operatingSystem] + (platform.deviceKind === "phone" ? " phone" : " PC");
}
