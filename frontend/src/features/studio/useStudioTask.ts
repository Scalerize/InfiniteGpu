import { useQuery } from "@tanstack/react-query";
import { getTask } from "../requestor/api";
import { requestKeys } from "../requestor/queries/pages";
import { hasFinished } from "../requestor/taskStatus";

export function useStudioTask(account: string, taskId: string, enabled: boolean) {
  return useQuery({
    queryKey: requestKeys.detail(account, taskId),
    queryFn: ({ signal }) => getTask(taskId, signal),
    enabled: !!account && enabled,
    staleTime: ({ state }) => state.data && hasFinished(state.data.status) ? 60_000 : 0,
    refetchInterval: ({ state }) => state.data && !hasFinished(state.data.status) ? 15_000 : false,
  });
}
