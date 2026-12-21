import { skipToken, useQuery } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { requestKeys } from "./pages";
import type { TaskActivity } from "../taskActivity";

/** Hub updates are ephemeral. Confirmed outcomes always come from task history. */
export function useTaskActivity(taskId: string) {
  const account = useAuthStore(state => state.user?.id) ?? "";
  return useQuery<TaskActivity>({
    queryKey: requestKeys.progress(account, taskId),
    queryFn: skipToken,
    staleTime: Infinity,
    gcTime: 30_000,
  }).data;
}
