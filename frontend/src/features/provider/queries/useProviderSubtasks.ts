import { useInfiniteQuery } from "@tanstack/react-query";
import { flattenPages } from "../../../shared/utils/flattenPages";
import { useAuthStore } from "../../auth/stores/authStore";
import { fetchProviderSubtasks, nextProviderPage, type ProviderCursor } from "../api";
import type { ProviderSubtaskDto } from "../types";

export function useProviderSubtasks(key: readonly string[], device: string | null, enabled: boolean) {
  const account = useAuthStore(state => state.user);
  return useInfiniteQuery({
    queryKey: [...key, account?.id, device],
    queryFn: ({ pageParam, signal }) => fetchProviderSubtasks(device, pageParam, signal),
    initialPageParam: null as ProviderCursor | null,
    getNextPageParam: nextProviderPage,
    select: flattenPages<ProviderSubtaskDto>,
    enabled: enabled && !!account?.id,
    refetchInterval: 60_000,
    staleTime: 15_000,
  });
}
