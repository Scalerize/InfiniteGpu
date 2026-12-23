import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { DesktopBridge, type SharingChange } from "../../../shared/services/DesktopBridge";
import { useAuthStore } from "../../auth/stores/authStore";
import { recordFirstSharing } from "../../auth/acquisition";
import { providerDevicesKey } from "./useProviderDevices";

export function useSharing() {
  const account = useAuthStore(state => state.user?.id);
  const available = DesktopBridge.isAvailable();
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
  const status = state.data;
  const retry = !status && state.isError && available && !!account ? state.refetch : undefined;
  const notice = !available ? "Open InfiniteGPU on Windows to manage sharing."
    : retry ? "Couldn’t load sharing settings."
    : !account || (status && !status.signedIn) ? "Waiting for Windows to confirm your sign-in…"
    : "Checking sharing settings…";
  return { status, notice, retry, checking: state.isFetching, change };
}
