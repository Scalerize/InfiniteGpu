import { useInfiniteQuery } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { getSubtask, getTaskSubtasks } from "../api";
import { hasFinished } from "../taskStatus";
import { flattenPages, nextPage, requestKeys } from "./pages";

export function useTaskSubtasksQuery(taskId: string, enabled = true) {
  const owner = useAuthStore(state => state.user?.id) ?? "";
  return useInfiniteQuery({
    queryKey: requestKeys.work(owner, taskId),
    queryFn: ({ pageParam, signal }) => getTaskSubtasks(taskId, signal, pageParam),
    enabled: enabled && !!owner && !!taskId,
    initialPageParam: 0,
    getNextPageParam: nextPage,
    select: flattenPages,
    staleTime: 5_000,
    gcTime: 30_000,
    refetchInterval: query => query.state.data?.pages.every(rows => rows.every(row => hasFinished(row.status)))
      ? 60_000 : 20_000,
  });
}

export function useSubtaskDetails(taskId: string, workId: string) {
  const owner = useAuthStore(state => state.user?.id) ?? "";
  return useInfiniteQuery({
    queryKey: requestKeys.timeline(owner, taskId, workId),
    queryFn: ({ pageParam, signal }) => getSubtask(taskId, workId, pageParam, signal),
    enabled: !!owner && !!taskId && !!workId,
    initialPageParam: 0,
    getNextPageParam: (last, pages, skip) => nextPage(last.timeline, pages, skip),
    select: result => ({
      ...result.pages[0],
      timeline: flattenPages({ pages: result.pages.map(page => page.timeline) }),
    }),
    staleTime: 5_000,
    gcTime: 0,
    refetchInterval: query => {
      const row = query.state.data?.pages[0];
      return row && !hasFinished(row.status) ? 20_000 : false;
    },
  });
}
