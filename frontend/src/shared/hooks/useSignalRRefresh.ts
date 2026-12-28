import type { InfiniteData } from "@tanstack/react-query";
import { useEffect } from "react";
import { useMatch } from "react-router-dom";
import { DesktopBridge } from "../services/DesktopBridge";
import { host } from "../host";
import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import { useAuthStore } from "../../features/auth/stores/authStore";
import { invalidateDeviceSubtasksKey } from "../../features/provider/queries/useDeviceSubtasksQuery";
import { invalidateAvailableSubtasksKey } from "../../features/provider/queries/useAvailableSubtasksQuery";
import { providerDevicesKey } from "../../features/provider/queries/useProviderDevices";
import type { ProviderSubtaskDto } from "../../features/provider/types";
import { requestKeys } from "../../features/requestor/queries/pages";
import { recordProgress, type TaskActivity } from "../../features/requestor/taskActivity";
import type { SubtaskProgressUpdate } from "../../features/requestor/types";
import { appQueryClient } from "../providers/queryClient";
import { API_BASE_URL } from "../utils/apiClient";

/** Progress stays local. Coalesce lifecycle events so a synchronized round triggers one refresh. */
export function useSignalRRefresh() {
  const account = useAuthStore(state => state.user?.id);
  const observeQueue = !!useMatch("/tasks");
  const token = useAuthStore(state => state.token);

  useEffect(() => () => {
    if (account) void appQueryClient.resetQueries({ queryKey: requestKeys.activity(account) });
  }, [account]);

  useEffect(() => {
    if (!account || !token) return;
    const owner = account;
    let disposed = false;
    let retry: number | undefined;
    const timers = new Set<number>();
    const connection = new HubConnectionBuilder()
      .withUrl(`${API_BASE_URL}/taskhub`, { accessTokenFactory: () => token })
      .withAutomaticReconnect({
        nextRetryDelayInMilliseconds: context => [0, 2_000, 5_000, 10_000][context.previousRetryCount] ?? 30_000,
      })
      // Hub errors may include a URL bearing an access token.
      .configureLogging(LogLevel.None)
      .build();

    function coalesce(keys: readonly string[][], delay: number) {
      let scheduled = false;
      let dirty = false;
      return function reload() {
        if (disposed) return;
        dirty = true;
        if (scheduled) return;
        scheduled = true;
        const timer = window.setTimeout(async () => {
          timers.delete(timer);
          dirty = false;
          await Promise.all(keys.map(queryKey =>
            appQueryClient.invalidateQueries({ queryKey }, { cancelRefetch: false })));
          scheduled = false;
          if (dirty) reload();
        }, delay);
        timers.add(timer);
      };
    }
    const reloadRequests = coalesce([[...requestKeys.account(owner)], [...requestKeys.subtasks(owner)]], 1_000);
    const reloadQueue = coalesce([[...invalidateDeviceSubtasksKey, owner], [...invalidateAvailableSubtasksKey, owner],
      [...providerDevicesKey, owner]], 3_000);

    connection.on("OnProgressUpdate", (event: SubtaskProgressUpdate) => {
      if (disposed || !event?.subtask?.taskId || !event.subtask.id || !Number.isFinite(event.progress)) return;
      if (observeQueue) {
        appQueryClient.setQueriesData<InfiniteData<ProviderSubtaskDto[]>>(
          { queryKey: [...invalidateDeviceSubtasksKey, account] },
          data => data && {
            ...data,
            pages: data.pages.map(rows => rows.map(row =>
              row.id !== event.subtask.id || row.status === "Completed" || row.status === "Failed"
                ? row
                : { ...row, status: "Executing", progress: event.progress })),
          }
        );
      }
      const key = requestKeys.progress(account, event.subtask.taskId);
      // Do not retain streaming text when nobody is viewing the request.
      if (appQueryClient.getQueryCache().find({ queryKey: key })?.getObserversCount()) {
        appQueryClient.setQueryData<TaskActivity>(key, previous => recordProgress(previous, event));
      }
    });

    connection.on("TaskUpdated", (task?: { id: string; status: string | number }) => {
      if (!disposed && task?.id && (task.status === "Pending" || task.status === 0)) {
        void appQueryClient.resetQueries({ queryKey: requestKeys.progress(owner, task.id), exact: true });
      }
      reloadRequests();
    });
    for (const name of ["TaskCompleted", "TaskFailed"]) connection.on(name, reloadRequests);
    if (observeQueue) connection.on("OnAvailableSubtasksChanged", reloadQueue);

    const observe = async () => {
      if (disposed || !observeQueue) return;
      // Only the native worker can opt in, attach hardware and accept an execution lease.
      await connection.invoke("ObserveAvailableTasks").catch(() => undefined);
    };
    const resync = () => {
      reloadRequests();
      if (observeQueue) reloadQueue();
    };
    connection.onreconnected(async () => { await observe(); resync(); });
    const start = async () => {
      if (disposed || connection.state !== HubConnectionState.Disconnected) return;
      window.clearTimeout(retry);
      try {
        await connection.start();
        await observe();
        if (retry != null) resync();
      } catch {
        if (!disposed) retry = window.setTimeout(start, 30_000);
      }
    };
    const unsubscribe = host.mobile ? DesktopBridge.on("app:resume", () => void start()) : undefined;
    void start();
    return () => {
      disposed = true;
      unsubscribe?.();
      window.clearTimeout(retry);
      for (const timer of timers) window.clearTimeout(timer);
      void connection.stop().catch(() => undefined);
    };
  }, [account, observeQueue, token]);
}
