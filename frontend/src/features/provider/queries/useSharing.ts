import { host } from "../../../shared/host";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { DesktopBridge, type SharingChange } from "../../../shared/services/DesktopBridge";
import { useAuthStore } from "../../auth/stores/authStore";
import { recordFirstSharing } from "../../auth/acquisition";
import { providerDevicesKey } from "./useProviderDevices";

export function useSharing() {
  const account = useAuthStore(state => state.user?.id);
  const available = DesktopBridge.isAvailable() && host.acceptsMethod("provider:getSharing") && host.acceptsMethod("provider:setSharing");
  const client = useQueryClient();
  const key = ["desktop", "sharing", account] as const;
  const change = useMutation({
    mutationFn: async (value: SharingChange) => {
      const updated = await DesktopBridge.sharing(value);
      if (updated.enabled !== value.enabled) throw new Error("Sharing was not updated.");
      return updated;
    },
    onMutate: () => client.cancelQueries({ queryKey: key }),
    onSuccess: status => {
      client.setQueryData(key, status);
      void client.invalidateQueries({ queryKey: [...providerDevicesKey, account] });
      if (account && status.enabled) void recordFirstSharing(account);
    },
    onError: () => { void client.invalidateQueries({ queryKey: key }); },
    retry: false,
    networkMode: "always",
    gcTime: 0,
  });
  const state = useQuery({
    queryKey: key, queryFn: () => DesktopBridge.sharing(),
    enabled: !!account && available && !change.isPending,
    refetchInterval: 5_000, staleTime: 2_000, gcTime: 0, retry: false, networkMode: "always",
  });
  // Keep the native status query alive while the service is disabled, including on resume.
  const visible = !host.mobile || (available && state.data?.sharingAllowed === true);
  const status = visible ? state.data : undefined;
  const retry = !status && state.isError && available && !!account ? state.refetch : undefined;
  const notice = !available ? host.mobile ? "Sharing is unavailable on this phone." : "Open the InfiniteGPU app to manage sharing."
    : retry ? "Couldn’t load sharing settings."
    : !account || (status && !status.signedIn) ? "Waiting for the app to confirm your sign-in…"
    : "Checking sharing settings…";
  return { available, visible, status, notice, retry, checking: state.isFetching, change };
}
