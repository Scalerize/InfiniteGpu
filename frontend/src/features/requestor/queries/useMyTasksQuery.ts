import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { getMyTasks, getRequestTotals } from "../api";
import type { RequestorTaskStatus } from "../types";
import { flattenPages, nextPage, requestKeys } from "./pages";

export const useMyTasksQuery = (status?: RequestorTaskStatus) => {
  const user = useAuthStore(state => state.user);
  return useInfiniteQuery({
    queryKey: requestKeys.tasks(user?.id ?? "", status),
    queryFn: ({ pageParam, signal }) => getMyTasks(status, signal, pageParam),
    enabled: !!user?.id,
    initialPageParam: 0,
    getNextPageParam: nextPage,
    select: flattenPages,
    refetchInterval: 60_000,
    staleTime: 15_000,
  });
};

export const invalidateMyTasksQueryKey = requestKeys.lists;

export function useRequestTotals() {
  const owner = useAuthStore(state => state.user?.id);
  return useQuery({
    queryKey: [...requestKeys.account(owner ?? ""), "summary"],
    queryFn: ({ signal }) => getRequestTotals(signal), enabled: !!owner,
    staleTime: 15_000, refetchInterval: 60_000, retry: 1,
  });
}
