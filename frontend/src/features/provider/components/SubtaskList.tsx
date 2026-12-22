import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { PageActions } from "../../../shared/components/PageActions";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { formatDuration, taskCost } from "../../../shared/utils/taskDisplay";
import "./subtask-list.css";
import { Clock, Gauge, Rocket, Timer, Wallet } from "lucide-react";
import { useAvailableSubtasksQuery } from "../queries/useAvailableSubtasksQuery";
import { useDeviceIdentifierQuery } from "../queries/useDeviceIdentifierQuery";
import { useDeviceSubtasksQuery } from "../queries/useDeviceSubtasksQuery";
import type { ResourceSpecification, SubtaskStatus } from "../types";
import { getRelativeTime } from "../../../shared/utils/dateTime";

const SUBTASK_STATE_DISPLAY: Record<
  SubtaskStatus,
  {
    label: "Pending" | "Assigned" | "In Progress" | "Failed" | "Succeeded";
    badgeClass: string;
    indicatorClass: string;
  }
> = {
  Pending: {
    label: "Pending",
    badgeClass: "border-indigo-200 bg-indigo-50 text-indigo-700 dark:border-indigo-900 dark:bg-indigo-950/50 dark:text-indigo-400",
    indicatorClass: "bg-indigo-500 dark:bg-indigo-400",
  },
  Assigned: {
    label: "Assigned",
    badgeClass: "border-indigo-200 bg-indigo-50 text-indigo-700 dark:border-indigo-900 dark:bg-indigo-950/50 dark:text-indigo-400",
    indicatorClass: "bg-indigo-500 dark:bg-indigo-400",
  },
  Executing: {
    label: "In Progress",
    badgeClass: "border-indigo-200 bg-indigo-50 text-indigo-700 dark:border-indigo-900 dark:bg-indigo-950/50 dark:text-indigo-400",
    indicatorClass: "bg-indigo-500 dark:bg-indigo-400",
  },
  Completed: {
    label: "Succeeded",
    badgeClass: "border-emerald-200 bg-emerald-50 text-emerald-700 dark:border-emerald-900 dark:bg-emerald-950/50 dark:text-emerald-400",
    indicatorClass: "bg-emerald-500 dark:bg-emerald-400",
  },
  Failed: {
    label: "Failed",
    badgeClass: "border-rose-200 bg-rose-50 text-rose-700 dark:border-rose-900 dark:bg-rose-950/50 dark:text-rose-400",
    indicatorClass: "bg-rose-500 dark:bg-rose-400",
  },
};

interface SubtaskListProps {
  executingSubtaskId?: string;
}

export const SubtaskList = ({ executingSubtaskId }: SubtaskListProps) => {
  const deviceIdentifierQuery = useDeviceIdentifierQuery();
  const deviceIdentifier = deviceIdentifierQuery.data ?? null;

  const deviceSubtasksQuery = useDeviceSubtasksQuery(deviceIdentifier);
  const availableSubtasksQuery = useAvailableSubtasksQuery(!deviceIdentifierQuery.isLoading && !deviceIdentifier);

  const useDeviceAssignments = !!deviceIdentifier;
  const activeQuery = useDeviceAssignments
    ? deviceSubtasksQuery
    : availableSubtasksQuery;

  const isLoading = deviceIdentifierQuery.isLoading || activeQuery.isLoading;
  const isError = activeQuery.isError;
  const data = activeQuery.data;

  if (isLoading) {
    return (
      <LoadingText className="rounded-lg border border-dashed border-slate-300 p-6 text-center dark:border-slate-700">
        {useDeviceAssignments
          ? "Loading subtasks assigned to this device…"
          : "Loading subtasks for your capabilities…"}
      </LoadingText>
    );
  }

  if (isError && !data) {
    return (
      <Message variant="danger">
        Unable to load subtasks. Please retry shortly.
      </Message>
    );
  }

  if (!data?.length) {
    return (
      <div className="rounded-lg border border-slate-200 bg-white p-6 text-center dark:border-slate-700 dark:bg-slate-900">
        <div className="subtask-card flex flex-col items-center gap-2 text-sm text-slate-500 dark:text-slate-400">
          <Rocket className="h-6 w-6 text-slate-400 dark:text-slate-500" />
          <span>
            {useDeviceAssignments
              ? "No subtasks are currently assigned to this device."
              : "No subtasks match your declared resources right now."}
          </span>
          <span>Manage sharing on the Dashboard. Assigned tasks appear here automatically.</span>
        </div>
      </div>
    );
  }

  return (
    <>
    <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
      {data.map((subtask) => {
        const isExecuting = executingSubtaskId === subtask.id || subtask.status === "Executing";
        const requirements = describeRequirements(subtask.resourceRequirements);
        const displayState =
          SUBTASK_STATE_DISPLAY[subtask.status] ??
          SUBTASK_STATE_DISPLAY.Pending;

        return (
          <div
            key={subtask.id}
            className={`subtask-card group h-full rounded-xl border bg-white shadow-sm transition hover:border-slate-300 dark:bg-slate-900 dark:hover:border-slate-600 ${
              isExecuting ? "border-indigo-200 dark:border-indigo-800" : "border-slate-200 dark:border-slate-700"
            }`}
          >
            <div className="flex flex-col gap-3 p-5 md:flex-row md:items-start md:justify-between">
              <div className="flex flex-1 flex-col gap-3">
                <div className="flex flex-wrap items-center gap-2 text-sm font-semibold text-slate-700 dark:text-slate-200">
                  <Gauge className="h-4 w-4 text-indigo-500 dark:text-indigo-400" />
                  <span>{subtask.taskType === "Train" ? "Training" : "Inference"}</span>
                  <span
                    className={`inline-flex items-center gap-2 rounded-full border px-3 py-1 text-xs font-semibold ${displayState.badgeClass}`}
                  >
                    <span
                      className={`h-2.5 w-2.5 rounded-full ${displayState.indicatorClass}`}
                    />
                    <span>{displayState.label}</span>
                  </span>
                </div>
                <div className="flex items-center gap-2 text-xs text-slate-500 dark:text-slate-400">
                  <Clock className="h-3 w-3 text-slate-400 dark:text-slate-500" />
                  <span>Queued {getRelativeTime(subtask.createdAtUtc)}</span>
                </div>
                {!!requirements && (
                  <p className="text-xs text-slate-600 dark:text-slate-300">{requirements}</p>
                )}
                {isExecuting && (
                  <div className="flex items-center gap-3 text-xs tabular-nums text-slate-600 dark:text-slate-300">
                    <ProgressBar label="Task progress" value={subtask.progress} className="h-1.5 min-w-0 flex-1" />
                    {Math.round(subtask.progress)}%
                  </div>
                )}
                <div className="grid gap-2 text-sm sm:grid-cols-2">
                  <InfoStat
                    icon={<Timer className="h-4 w-4" />}
                    label="Duration"
                    value={formatDuration(subtask.durationSeconds)}
                  />
                  <InfoStat
                    icon={<Wallet className="h-4 w-4" />}
                    label={subtask.status === "Completed" ? "Earnings" : "Estimated earnings"}
                    value={taskCost(subtask.costUsd ?? subtask.estimatedEarnings)}
                  />
                </div>
              </div>
            </div>
          </div>
        );
      })}
    </div>
    <PageActions query={activeQuery} label="subtasks" />
    </>
  );
};

function describeRequirements(resources: ResourceSpecification) {
  function mib(value: number) {
    return `${Math.ceil(value / 1048576).toLocaleString()} MiB`;
  }
  return [
    resources.requiresGpu ? "GPU" : resources.requiresNpu ? "NPU" : "",
    resources.ramBytes > 0 && `${mib(resources.ramBytes)} RAM`,
    resources.videoMemoryBytes > 0 && `${mib(resources.videoMemoryBytes)} VRAM`,
    resources.diskBytes > 0 && `${mib(resources.diskBytes)} disk`,
    resources.minimumComputeTops > 0 && `${resources.minimumComputeTops} TOPS`,
    resources.minimumNetworkMbps > 0 && `${resources.minimumNetworkMbps} Mbps`,
  ].filter(Boolean).join(" · ");
}

const InfoStat = ({
  icon,
  label,
  value,
}: {
  icon: React.ReactNode;
  label: string;
  value: string;
}) => (
  <div className="flex items-center gap-2 rounded-md border border-slate-200 bg-slate-50 px-3 py-2 text-xs text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-300">
    <span className="text-slate-400 dark:text-slate-500">{icon}</span>
    <div className="flex flex-col">
      <span className="font-medium text-slate-500 dark:text-slate-400">{label}</span>
      <span className="text-slate-700 dark:text-slate-200">{value}</span>
    </div>
  </div>
);
