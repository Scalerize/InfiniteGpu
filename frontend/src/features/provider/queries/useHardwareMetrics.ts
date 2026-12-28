import { host } from "../../../shared/host";
import { useQuery } from "@tanstack/react-query";
import { DesktopBridge } from "../../../shared/services/DesktopBridge";

export function useHardwareMetrics(refreshOnOpen = false) {
  return useQuery({
    queryKey: ["hardware", "measurements"],
    queryFn: () => DesktopBridge.getHardwareMetrics(),
    enabled: DesktopBridge.isAvailable() && host.acceptsMethod("hardware:getMetrics"),
    refetchInterval: 60_000,
    staleTime: refreshOnOpen ? 0 : 60_000,
    refetchOnWindowFocus: true,
    networkMode: "always",
    retry: false,
  });
}
