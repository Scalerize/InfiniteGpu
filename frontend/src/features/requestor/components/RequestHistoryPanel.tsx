import { PythonSessions } from "./PythonSessions";
import { host } from "../../../shared/host";
import { useCallback, useMemo, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { getTask } from "../api";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Check, ChevronRight, ClipboardList, Clock, Copy, Square } from "lucide-react";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { LoadingText } from "../../../shared/components/LoadingText";
import { Message } from "../../../shared/components/Message";
import { PageActions } from "../../../shared/components/PageActions";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { StatusLabel } from "../../../shared/components/StatusLabel";
import { SummaryMetric } from "../../../shared/components/SummaryMetric";
import { getRelativeTime } from "../../../shared/utils/dateTime";
import { taskCost, formatDuration } from "../../../shared/utils/taskDisplay";
import { useAuthStore } from "../../auth/stores/authStore";
import { cancelTask } from "../api";
import { artifactName, languageModel } from "../artifacts";
import { requestKeys } from "../queries/pages";
import { useMyTasksQuery, useRequestTotals } from "../queries/useMyTasksQuery";
import { useTaskActivity } from "../queries/useTaskActivity";
import type { Mode } from "../requestDraft";
import { activityPercent, progressPercent } from "../taskActivity";
import { hasFinished } from "../taskStatus";
import { RequestorTaskType, type AdapterSource, type RequestorTaskDto } from "../types";
import { livePercent } from "../workResults";
import { ArtifactDownload } from "./ArtifactDownload";
import { SubtasksDialog } from "./SubtasksDialog";
import "./request-history.css";

const states = {
  Pending: { tone: "muted", label: "Pending" },
  Assigned: { tone: "active", label: "Assigned" },
  InProgress: { tone: "active", label: "In progress" },
  Completed: { tone: "online", label: "Completed" },
  Failed: { tone: "failed", label: "Failed" },
} as const;

const TASK_TYPE_LABEL: Record<RequestorTaskType, string> = {
  [RequestorTaskType.Train]: "Training",
  [RequestorTaskType.Inference]: "Inference",
};

function taskLabel(task: RequestorTaskDto) {
  return task.name?.trim() || languageModel(task.modelUrl)?.model || `${TASK_TYPE_LABEL[task.type]} workload`;
}

function RequestState({ task }: { task: RequestorTaskDto }) {
  const { tone, label } = states[task.status];
  return <div className="space-y-1">
    <StatusLabel tone={tone}>{label}</StatusLabel>
    {!hasFinished(task.status) && <LiveStatus task={task} />}
  </div>;
}

function LiveStatus({ task }: { task: RequestorTaskDto }) {
  const activity = useTaskActivity(task.id);
  const latest = activity?.language;
  const percent = progressPercent(livePercent(task, activityPercent(activity, task.subtasksCount)));
  if (!percent && !latest && task.status === "Pending") return null;
  return (
    <div className="space-y-1 text-xs tabular-nums text-slate-600 dark:text-slate-300">
      <div className="flex items-center gap-2">
        <ProgressBar label="Request progress" value={percent} className="h-1.5 min-w-0 max-w-24 flex-1" />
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
      {cancel.isError && <Message variant="danger" compact className="w-full">Couldn’t stop the task.</Message>}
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
      className="inline-flex items-center gap-1 text-xs text-slate-500 dark:text-slate-400 font-mono truncate max-w-full rounded focus-visible:outline-2 focus-visible:outline-indigo-500 hover:text-slate-700 dark:hover:text-slate-300 transition-colors cursor-pointer"
      title={id}
      aria-label={copied ? "Task ID copied" : "Copy task ID"}
    >
      <span className="truncate select-text">{id.slice(0, 8)}…</span>
      {copied ? (
        <Check className="h-3 w-3 shrink-0 text-emerald-500" />
      ) : (
        <Copy className="size-3 shrink-0" />
      )}
    </button>
  );
};

function RequestRow({ task, open }: { task: RequestorTaskDto; open: () => void }) {
  const name = artifactName(task.modelUrl);
  const slash = name.indexOf("/") + 1;
  const running = !hasFinished(task.status);
  const count = task.subtasksCount;
  return <tr className="request-row px-4 py-4 hover:bg-slate-50 @md:px-5 dark:hover:bg-slate-800/60">
    <td className="[grid-area:request]">
      <button type="button" onClick={open}
        className="block max-w-full rounded text-left text-base leading-snug font-semibold text-slate-900 hover:text-indigo-600 hover:underline focus-visible:outline-2 focus-visible:outline-indigo-500 dark:text-slate-100 dark:hover:text-indigo-300">
        {taskLabel(task)}
      </button>
      <div className="mt-1 flex flex-wrap items-center gap-x-2 gap-y-0.5 text-xs text-slate-600 dark:text-slate-400">
        <CopyableId id={task.id} />
        <time dateTime={task.createdAt} title={new Date(task.createdAt).toLocaleString()}>{getRelativeTime(task.createdAt)}</time>
      </div>
      <span className="mt-0.5 block text-xs text-slate-600 dark:text-slate-400">
        {task.personal ? host.mobile ? "My devices" : "My PCs" : task.mixed ? "Mixed" : "Network"}
        {task.studioConversationId && task.templateId && <Link className="text-indigo-600 hover:underline dark:text-indigo-300"
          to={"/studio/"+task.templateId+"/conversations/"+task.studioConversationId}> · Studio · v{task.templateVersion}</Link>}
        {task.viaApi && <span className="text-indigo-700 dark:text-indigo-300">
          {" · API"}{task.templateVersion ? ` · v${task.templateVersion}` : ""}{task.synthetic ? " · Synthetic" : ""}
        </span>}
      </span>
    </td>
    <td className="text-sm text-slate-600 [grid-area:model] dark:text-slate-300">
      <div className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1 @[40rem]:flex-col @[40rem]:items-start">
        <span className="max-w-full font-medium">{name.slice(0, slash)}<wbr />{name.slice(slash)}</span>
        <ArtifactDownload reference={task.modelUrl} />
      </div>
    </td>
    <td className="[grid-area:status]"><RequestState task={task} /></td>
    <td className="text-sm tabular-nums [grid-area:usage] @[40rem]:text-right">
      <div className="font-semibold text-slate-900 dark:text-slate-100">
        {running && !task.personal && <span className="text-xs font-normal text-slate-600 dark:text-slate-400">Max </span>}
        {task.personal ? "No charge" : taskCost(task.estimatedCost)}
      </div>
      <div className="mt-1 flex items-center gap-1 text-xs text-slate-600 @[40rem]:justify-end dark:text-slate-400" title="Compute time">
        <Clock aria-hidden size={12} className="shrink-0" />
        <span className="sr-only">Compute time </span>{formatDuration(task.durationSeconds)}
      </div>
    </td>
    <td className="flex flex-col items-end gap-1 [grid-area:actions]">
      <button type="button" onClick={open}
        className="inline-flex max-w-full items-center gap-1 rounded py-1 text-left text-sm font-semibold text-indigo-700 hover:underline focus-visible:outline-2 focus-visible:outline-indigo-500 dark:text-indigo-300">
        {task.status === "Completed" ? "View results" : `${count} ${count === 1 ? "subtask" : "subtasks"}`}
        <ChevronRight className="size-3.5 shrink-0" aria-hidden />
      </button>
      {running && <StopTask task={task} />}
    </td>
  </tr>;
}

interface RequestHistoryProps {
  onResume: (adapter: AdapterSource, mode: Mode) => void;
}

export function RequestHistoryPanel({ onResume }: RequestHistoryProps) {
  const [selection, select] = useState<RequestorTaskDto | null>(null);
  const history = useMyTasksQuery();
  const { data: totals, isPending: totalsPending } = useRequestTotals();
  const { data } = history;
  const [params, setParams] = useSearchParams();
  const linked = params.get("task");
  const account = useAuthStore(state => state.user?.id) ?? "";
  const taskId = selection?.id ?? linked ?? "";
  const listed = data?.find(row => row.id === taskId);
  const detail = useQuery({
    queryKey: requestKeys.detail(account, taskId),
    enabled: !!account && !!taskId && !listed,
    queryFn: ({ signal }) => getTask(taskId, signal),
    retry: false,
    refetchInterval: query => query.state.data && !hasFinished(query.state.data.status) ? 15_000 : false,
  });
  const selected = listed ?? detail.data ?? selection;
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

  const partial = !totals && !!history.hasNextPage;
  const known = !!totals || !!data;

  return <div className="@container space-y-5">
    <dl aria-label="Request summary" aria-busy={totalsPending}
      className="flex flex-wrap justify-between gap-2 @md:grid @md:grid-cols-3 @md:gap-4">
      <SummaryMetric label="Active" value={known ? recent.active.toLocaleString() : "—"} helper="Waiting or running" />
      <SummaryMetric label="Completion · 24h" value={recent.rate}
        helper={known ? `${recent.completed}/${recent.count} requests completed` : undefined} />
      <SummaryMetric label="Total charged" value={known ? taskCost(recent.cost) : "—"} helper="All settled charges" />
    </dl>
    {partial && <p className="text-xs text-slate-600 dark:text-slate-400">Totals cover loaded requests only.</p>}

    {host.pythonDelegation && account && <PythonSessions key={account} account={account} />}
    <ListPanel busy={history.isFetching}>
      {history.isLoading ? <LoadingText className="p-5">Loading requests…</LoadingText> :
        history.isError && !data ? <Message variant="danger" className="m-4">Unable to load request history.</Message> :
        !data?.length ? <EmptyState icon={ClipboardList} title="No requests yet"
          description={host.canCreate ? "Choose New request to run a model on your devices or on the network." : "Runs from Studio and your other devices will appear here."} /> :
        <div className="request-history">
          <table aria-label="Request history" className="block w-full text-left text-sm">
            <thead className="sr-only @[56rem]:not-sr-only @[56rem]:block">
              <tr className="request-row border-b border-slate-200 bg-slate-50 px-5 py-2.5 text-[13px] text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-300 [&>th]:font-semibold">
                <th scope="col">Request</th>
                <th scope="col">Model</th>
                <th scope="col">Status</th>
                <th scope="col" className="text-right">Cost &amp; time</th>
                <th scope="col" className="text-right">Actions</th>
              </tr>
            </thead>
            <tbody className="block divide-y divide-slate-200 dark:divide-slate-700">
              {data.map(task => <RequestRow key={task.id} task={task} open={() => select(task)} />)}
            </tbody>
          </table>
        </div>}
      <PageActions query={history} label="requests" />
    </ListPanel>
    {selected && <SubtasksDialog key={selected.id} task={selected} taskLabel={taskLabel(selected)}
      onDismiss={() => {select(null);if(linked)setParams({}, {replace:true});}}
      onResume={(adapter, mode) => { select(null); if(linked)setParams({}, {replace:true}); onResume(adapter, mode); }} />}
  </div>;
}
