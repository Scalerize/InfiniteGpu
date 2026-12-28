import { host, type Platform } from "../../../shared/host";
import { useQuery } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { fetchProviderDevices } from "../api";
import { useDeviceIdentifierQuery } from "./useDeviceIdentifierQuery";
import type { ProviderDevice } from "../types";

export const providerDevicesKey = ["provider", "devices"] as const;

export function useProviderDevices() {
  const owner = useAuthStore(state => state.user?.id);
  const identifier = useDeviceIdentifierQuery();
  const devices = useQuery({
    queryKey: [...providerDevicesKey, owner, identifier.data],
    queryFn: ({ signal }) => fetchProviderDevices(identifier.data ?? null, signal),
    enabled: !!owner && !identifier.isPending,
    staleTime: 10_000,
    refetchInterval: 30_000,
    refetchOnWindowFocus: true,
  });
  const local = devices.data?.find(device => device.isCurrent);
  return { devices, local, identified: !!identifier.data };
}

export function deviceName(device?: ProviderDevice) {
  const prefix = device?.deviceKind === "phone" ? "Phone " : "PC ";
  return device?.displayName?.trim() || (device?.id ? prefix + device.id.slice(0, 6).toUpperCase() : host.currentDevice);
}

const osNames = { windows: "Windows", android: "Android", ios: "iOS" } as const;

export function deviceDescription(platform: Platform, current = false) {
  return osNames[platform.operatingSystem] + (current ? "" : platform.deviceKind === "phone" ? " phone" : " PC");
}
