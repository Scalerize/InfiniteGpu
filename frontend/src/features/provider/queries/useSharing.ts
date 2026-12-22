import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { DesktopBridge, type SharingChange } from "../../../shared/services/DesktopBridge";
import { useAuthStore } from "../../auth/stores/authStore";

export function useSharing() {
  const account = useAuthStore(state => state.user?.id);
  const client = useQueryClient();
  const key = ["desktop", "sharing", account] as const;
  const change = useMutation({
    mutationFn: async (value: SharingChange) => {
      const updated = await DesktopBridge.sharing(value);
      if (updated.enabled !== value.enabled) throw new Error("Sharing was not updated.");
      return updated;
    },
    onMutate: () => client.cancelQueries({ queryKey: key }),
    onSuccess: status => client.setQueryData(key, status),
    onError: () => { void client.invalidateQueries({ queryKey: key }); },
    retry: false,
    networkMode: "always",
    gcTime: 0,
  });
  const state = useQuery({
    queryKey: key, queryFn: () => DesktopBridge.sharing(),
    enabled: !!account && DesktopBridge.isAvailable() && !change.isPending,
    refetchInterval: 5_000, staleTime: 2_000, gcTime: 0, retry: false, networkMode: "always",
  });
  return { status: state.data, loading: state.isLoading, change };
}
