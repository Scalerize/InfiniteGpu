import { Monitor, Smartphone } from "lucide-react";
import type { Platform } from "../../../shared/host";

export function DeviceIcon({ platform, size = 18 }: { platform: Platform; size?: number }) {
  const Icon = platform.deviceKind === "phone" ? Smartphone : Monitor;
  return <Icon size={size} aria-hidden className="shrink-0" />;
}
