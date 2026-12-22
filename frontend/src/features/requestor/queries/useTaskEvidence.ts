import { useQuery } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { getReceipt, getTopology } from "../api/taskEvidence";
import type { RequestorTaskDto } from "../types";
import { hasFinished } from "../taskStatus";
import { requestKeys } from "./pages";

export function useTaskEvidence(task: RequestorTaskDto) {
  const owner = useAuthStore(state => state.user?.id) ?? "";
  const common = {
    enabled: !!owner && !!task.id, refetchInterval: hasFinished(task.status) ? false as const : 15_000,
    staleTime: 5000, gcTime: 30_000, retry: 1,
  };
  const key = requestKeys.work(owner, task.id);
  const graph = useQuery({ ...common, queryKey: [...key, "topology"],
    queryFn: ({ signal }) => getTopology(task.id, signal) });
  const receipt = useQuery({ ...common, queryKey: [...key, "receipt"],
    queryFn: ({ signal }) => getReceipt(task.id, signal) });
  return { graph, receipt };
}
