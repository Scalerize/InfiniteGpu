import { SummaryCard } from "../../../shared/components/SummaryCard";
import { Message } from "../../../shared/components/Message";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { type JSX, useCallback, useMemo, useState } from "react";
import {
  Check,
  CheckCircle2,
  Clock,
  Copy,
  FolderTree,
  Loader2,
  Plus,
  Receipt,
  Square,
  UserCheck,
  XCircle,
} from "lucide-react";
import { NewTaskRequestDialog } from "./NewTaskRequestDialog";
import { SubtasksDialog } from "./SubtasksDialog";
import { DataTable } from "../../../shared/components/DataTable";
import { useMyTasksQuery, useRequestTotals } from "../queries/useMyTasksQuery";
import { cancelTask } from "../api";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { requestKeys } from "../queries/pages";
import { useTaskActivity } from "../queries/useTaskActivity";
import { taskCost, formatDuration } from "../../../shared/utils/taskDisplay";
import { PageActions } from "../../../shared/components/PageActions";
import { ArtifactDownload } from "./ArtifactDownload";
import { artifactName, languageModel } from "../artifacts";
import { livePercent } from "../workResults";
import { progressPercent } from "../taskActivity";
import type { AdapterSource } from "../types";
import type { Mode } from "../requestDraft";
import { hasFinished } from "../taskStatus";
import type { RequestorTaskDto } from "../types";
import { RequestorTaskStatus, RequestorTaskType } from "../types";
import { getRelativeTime } from "../../../shared/utils/dateTime";
import "./request-history.css";

const STATUS_BADGE_BY_STATUS: Record<
  RequestorTaskStatus,
  { bg: string; text: string; ring: string; icon: JSX.Element; label: string }
> = {
  [RequestorTaskStatus.Pending]: {
    bg: "bg-amber-50 dark:bg-amber-950/50",
    text: "text-amber-600 dark:text-amber-400",
    ring: "ring-amber-100 dark:ring-amber-900",
    icon: <Clock className="h-3.5 w-3.5" />,
    label: "Pending",
  },
  [RequestorTaskStatus.Assigned]: {
    bg: "bg-sky-50 dark:bg-sky-950/50",
    text: "text-sky-600 dark:text-sky-400",
    ring: "ring-sky-100 dark:ring-sky-900",
    icon: <UserCheck className="h-3.5 w-3.5" />,
    label: "Assigned",
  },
  [RequestorTaskStatus.InProgress]: {
    bg: "bg-indigo-50 dark:bg-indigo-950/50",
    text: "text-indigo-600 dark:text-indigo-400",
    ring: "ring-indigo-100 dark:ring-indigo-900",
    icon: <Loader2 className="h-3.5 w-3.5 motion-safe:animate-spin" />,
    label: "In progress",
  },
  [RequestorTaskStatus.Completed]: {
    bg: "bg-emerald-50 dark:bg-emerald-950/50",
    text: "text-emerald-600 dark:text-emerald-400",
    ring: "ring-emerald-100 dark:ring-emerald-900",
    icon: <CheckCircle2 className="h-3.5 w-3.5" />,
    label: "Completed",
  },
  [RequestorTaskStatus.Failed]: {
    bg: "bg-rose-50 dark:bg-rose-950/50",
    text: "text-rose-600 dark:text-rose-400",
    ring: "ring-rose-100 dark:ring-rose-900",
    icon: <XCircle className="h-3.5 w-3.5" />,
    label: "Failed",
  },
};

const TASK_TYPE_LABEL: Record<RequestorTaskType, string> = {
  [RequestorTaskType.Train]: "Training",
  [RequestorTaskType.Inference]: "Inference",
};


function taskLabel(task: RequestorTaskDto) {
  return task.name?.trim() || languageModel(task.modelUrl)?.model || `${TASK_TYPE_LABEL[task.type]} workload`;
}

function RequestState({ task }: { task: RequestorTaskDto }) {
  const { bg, text, ring, icon, label } = STATUS_BADGE_BY_STATUS[task.status];
  return (
    <div className="space-y-2">
      <span className={`text-nowrap inline-flex items-center gap-2 rounded-full px-3 py-1 text-xs font-medium ${bg} ${text} ring-1 ${ring}`}>
        {icon}{label}
      </span>
      {!hasFinished(task.status) && <LiveStatus task={task} />}
    </div>
  );
}

function LiveStatus({ task }: { task: RequestorTaskDto }) {
  const activity = useTaskActivity(task.id);
  const latest = activity?.language;
  const single = task.subtasksCount === 1 && activity ? Object.values(activity.steps)[0]?.percent : undefined;
  const percent = progressPercent(livePercent(task, latest ? 100 * latest.completed / latest.total : single));
  if (!percent && !latest && task.status === "Pending") return null;
  return (
    <div className="space-y-1 whitespace-nowrap text-xs tabular-nums text-slate-600 dark:text-slate-300">
      <div className="flex items-center gap-2">
        <ProgressBar label="Request progress" value={percent} className="h-1.5 w-16" />
        {percent}%
      </div>
      {latest && <p>{latest.completed}/{latest.total} {latest.phase === "training" ? "steps" : "tokens"}</p>}
      {latest?.loss != null && <p>Loss {latest.loss.toPrecision(4)}</p>}
    </div>
  );
}

function StopTask({ task }: { task: RequestorTaskDto }) {
  const [confirm, setConfirm] = useState(false);
  const owner = useAuthStore(state => state.user?.id) ?? "";
  const queries = useQueryClient();
  const cancel = useMutation({
    mutationFn: () => cancelTask(task.id),
    retry: false,
    networkMode: "always",
    onSuccess: async () => {
      await Promise.all([
        queries.invalidateQueries({ queryKey: requestKeys.account(owner) }),
        queries.invalidateQueries({ queryKey: requestKeys.work(owner, task.id) }),
      ]);
    },
  });
  return (
    <div className="space-y-1">
      <button type="button" disabled={cancel.isPending}
        onClick={() => confirm ? cancel.mutate() : setConfirm(true)}
        className="inline-flex items-center gap-1.5 text-nowrap rounded-lg border border-rose-200 bg-white px-3 py-1.5 text-xs font-semibold text-rose-600
          enabled:hover:border-rose-300 enabled:hover:bg-rose-50 enabled:hover:text-rose-700 disabled:cursor-wait
          focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-rose-600
          dark:border-rose-800 dark:bg-slate-800 dark:text-rose-400 dark:focus-visible:outline-rose-400
          dark:enabled:hover:border-rose-600 dark:enabled:hover:bg-rose-950 dark:enabled:hover:text-rose-300">
        <Square className="h-3.5 w-3.5" aria-hidden />
        {cancel.isPending ? "Stopping…" : confirm ? "Confirm stop" : "Stop task"}
      </button>
      {confirm && !cancel.isPending && <button type="button" onClick={() => setConfirm(false)}
        className="block w-full text-right text-xs text-slate-600 dark:text-slate-300">Keep running</button>}
      {cancel.isError && <Message variant="danger" compact className="max-w-44">Couldn’t stop the task.</Message>}
    </div>
  );
}
const CopyableId = ({ id }: { id: string }) => {
  const [copied, setCopied] = useState(false);
  const [failed, setFailed] = useState(false);

  const handleCopy = useCallback(
    (e: React.MouseEvent) => {
      e.stopPropagation();
      setFailed(false);
      if (!navigator.clipboard) return setFailed(true);
      navigator.clipboard.writeText(id).then(() => {
        setCopied(true);
        setTimeout(() => setCopied(false), 1500);
      }).catch(() => setFailed(true));
    },
    [id]
  );

  if (failed) return (
    <input type="text" readOnly aria-label="Task ID" value={id} onFocus={event => event.target.select()}
      className="w-full min-w-0 max-w-36 rounded border border-slate-300 bg-transparent p-1 font-mono text-xs dark:border-slate-700" />
  );
  return (
    <button
      type="button"
      onClick={handleCopy}
      className="inline-flex items-center gap-1 text-xs text-slate-500 dark:text-slate-400 font-mono truncate max-w-full group/copy hover:text-slate-700 dark:hover:text-slate-300 transition-colors cursor-pointer"
      title={id}
      aria-label={copied ? "Task ID copied" : "Copy task ID"}
    >
      <span className="truncate select-text">{id.slice(0, 8)}…</span>
      {copied ? (
        <Check className="h-3 w-3 shrink-0 text-emerald-500" />
      ) : (
        <Copy className="h-3 w-3 shrink-0 opacity-0 group-hover/copy:opacity-100 transition-opacity" />
      )}
    </button>
  );
};


interface AdapterRun {
  adapter: AdapterSource;
  mode: Mode;
}

export const RequestHistoryPanel = () => {
  const [newRequest, setNewRequest] = useState<AdapterRun | "new" | null>(null);
  const [selection, select] = useState<RequestorTaskDto | null>(null);
  const history = useMyTasksQuery();
  const { data: totals } = useRequestTotals();
  const { data } = history;
  const selected = data?.find(row => row.id === selection?.id) ?? selection;
  const recent = useMemo(() => {
    const rows = data ?? [];
    const cutoff = Date.now() - 86_400_000;
    const day = rows.filter(task => Date.parse(task.createdAt) >= cutoff);
    const completed = totals?.completed24h ?? day.filter(task => task.status === "Completed").length;
    const count = totals?.requested24h ?? day.length;
    return {
      active: totals?.active ?? rows.filter(task => !hasFinished(task.status)).length,
      completed, count,
      rate: count ? `${Math.round(completed / count * 100)}%` : "—",
      cost: totals?.chargedUsd ?? rows.reduce((amount, task) => hasFinished(task.status) ? amount + (task.estimatedCost || 0) : amount, 0),
    };
  }, [data, totals]);

  const tableColumns = useMemo(() => [
    {
      key: "request",
      header: "Request",
      headerClassName: "whitespace-nowrap pl-6 pr-3 py-3",
      cellClassName: "request-title max-w-xs pl-6 pr-3 py-4 align-top",
      render: (task: RequestorTaskDto) => (
        <div className="flex flex-col items-start gap-1">
          <button type="button" onClick={() => select(task)} className="text-left font-semibold text-slate-900 hover:text-indigo-600 hover:underline [overflow-wrap:anywhere] dark:text-slate-100 dark:hover:text-indigo-300">
            {taskLabel(task)}
          </button>
          <CopyableId id={task.id} />
          {task.viaApi && <span className="text-xs font-medium text-indigo-600 dark:text-indigo-300">
            API{task.templateVersion ? ` · v${task.templateVersion}` : ""}{task.synthetic ? " · Synthetic" : ""}
          </span>}
          <time className="text-xs text-slate-500 dark:text-slate-400" dateTime={task.createdAt}
            title={new Date(task.createdAt).toLocaleString()}>{getRelativeTime(task.createdAt)}</time>
        </div>
      ),
    },
    {
      key: "artifact",
      header: "Model",
      headerClassName: "whitespace-nowrap px-3 py-3",
      cellClassName: "request-model max-w-60 px-3 py-4 align-top",
      render: (task: RequestorTaskDto) => {
        const name = artifactName(task.modelUrl);
        const slash = name.indexOf("/") + 1;
        return (
          <div className="flex flex-col items-start gap-1">
            <span className="font-medium text-slate-700 [overflow-wrap:anywhere] dark:text-slate-300">
              {name.slice(0, slash)}<wbr />{name.slice(slash)}
            </span>
            <ArtifactDownload reference={task.modelUrl} />
          </div>
        );
      },
    },
    {
      key: "state",
      header: "State",
      headerClassName: "whitespace-nowrap px-3 py-3",
      cellClassName: "request-state px-3 py-4 align-top",
      render: (task: RequestorTaskDto) => <RequestState task={task} />,
    },
    {
      key: "duration",
      header: "Compute time",
      headerClassName: "whitespace-nowrap px-3 py-3",
      cellClassName: "request-duration px-3 py-4 align-top whitespace-nowrap",
      render: (task: RequestorTaskDto) => <>
        <span className="request-mobile-label">Compute time</span>{formatDuration(task.durationSeconds)}
      </>,
    },
    {
      key: "subtasks",
      header: "Results",
      headerClassName: "whitespace-nowrap px-3 py-3",
      cellClassName: "request-results px-3 py-4 align-top",
      render: (task: RequestorTaskDto) => (
        <button type="button" onClick={() => select(task)}
          className="inline-flex items-center gap-2 text-nowrap rounded-md border border-slate-200 bg-slate-50 px-2.5 py-1 text-xs font-medium text-slate-600 hover:border-indigo-200 hover:bg-indigo-50 hover:text-indigo-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-300 dark:hover:border-indigo-700 dark:hover:bg-indigo-950/30 dark:hover:text-indigo-400">
          <FolderTree className="h-3.5 w-3.5 text-indigo-500 dark:text-indigo-400" />
          {task.status === "Completed" ? "View results" : `${task.subtasksCount} ${task.subtasksCount === 1 ? "subtask" : "subtasks"}`}
        </button>
      ),
    },
    {
      key: "cost",
      header: "Cost",
      headerClassName: "whitespace-nowrap px-3 py-3",
      cellClassName: "request-cost px-3 py-4 align-top font-semibold text-slate-900 dark:text-slate-100",
      render: (task: RequestorTaskDto) => <>
        <span className="request-mobile-label">Cost</span>{taskCost(task.estimatedCost)}
        {!hasFinished(task.status) && <span className="block text-xs font-normal text-slate-500 dark:text-slate-400">Maximum</span>}
      </>,
    },
    {
      key: "actions",
      header: "Actions",
      headerClassName: "whitespace-nowrap pl-3 pr-6 py-3 text-right",
      cellClassName: "request-actions pl-3 pr-6 py-4 align-top text-right",
      render: (task: RequestorTaskDto) => !hasFinished(task.status)
        ? <StopTask task={task} /> : null,
    },
  ], []);

  return (
    <div className="space-y-6">
      <section className="grid gap-2 sm:grid-cols-3 sm:gap-4">
        <SummaryCard
          icon={<Loader2 className="h-5 w-5 text-indigo-500" />}
          title="Active requests"
          value={String(recent.active)}
          helper={!totals && history.hasNextPage ? "In loaded requests" : "Waiting or running"}
        />
        <SummaryCard
          icon={<CheckCircle2 className="h-5 w-5 text-emerald-500" />}
          title="24h completion rate"
          value={recent.rate}
          helper={`${recent.completed}/${recent.count} ${totals ? "" : "loaded "}requests completed`}
        />
        <SummaryCard
          icon={<Receipt className="h-5 w-5 text-amber-500" />}
          title="Total charged"
          value={taskCost(recent.cost)}
          helper={totals ? "All settled charges" : "Settled charges for loaded requests"}
        />
      </section>

      <section className="overflow-hidden rounded-xl border border-slate-200 bg-white shadow-sm dark:border-slate-700 dark:bg-slate-900">
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-slate-100 px-6 py-4 dark:border-slate-700">
          <div className="flex flex-col">
            <span className="text-sm font-semibold uppercase tracking-wide text-indigo-500 dark:text-indigo-400">
              Requests
            </span>
            <span className="text-sm text-slate-500 dark:text-slate-400">
              Open a request to follow progress and retrieve results.
            </span>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <button
              type="button"
              className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-semibold text-white shadow-sm transition hover:bg-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-300 focus:ring-offset-2 dark:bg-indigo-700 dark:hover:bg-indigo-600 dark:focus:ring-indigo-900 dark:focus:ring-offset-slate-900"
              onClick={() => setNewRequest("new")}
            >
              <Plus className="h-4 w-4" />
              New request
            </button>
          </div>
        </div>


        <div className="request-history">
          <DataTable data={data ?? []} columns={tableColumns} keyExtractor={task => task.id}
            isLoading={history.isLoading} isError={history.isError && !data}
            emptyMessage="Create your first request to run a model."
            errorMessage="Unable to load request history." />
        </div>
        <PageActions query={history} label="requests" />
      </section>
      {newRequest && <NewTaskRequestDialog open
        adapter={newRequest === "new" ? undefined : newRequest.adapter}
        mode={newRequest === "new" ? undefined : newRequest.mode}
        onDismiss={() => setNewRequest(null)} />}
      {selected && <SubtasksDialog key={selected.id} task={selected} taskLabel={taskLabel(selected)}
        onDismiss={() => select(null)}
        onResume={(adapter, mode) => { select(null); setNewRequest({ adapter, mode }); }} />}
    </div>
  );
};
