import { host } from "../../../shared/host";
import { useState } from "react";
import { Link } from "react-router-dom";
import { ClipboardList, Monitor } from "lucide-react";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { PageActions } from "../../../shared/components/PageActions";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { formatDuration, taskCost } from "../../../shared/utils/taskDisplay";
import { formatUtcToLocal, formatUtcToLocalFull } from "../../../shared/utils/dateTime";
import { useSharing } from "../queries/useSharing";
import { useDeviceSubtasksQuery } from "../queries/useDeviceSubtasksQuery";
import { deviceName } from "../queries/useProviderDevices";
import type { ProviderDevice, ProviderSubtaskDto, ResourceSpecification, TaskSource } from "../types";
import { detailLink, ProviderRow, ProviderStatus, rowHeading } from "./ProviderRow";

const columns = "grid-cols-[minmax(0,1.15fr)_minmax(0,1fr)_1rem] @2xl:grid-cols-[1.15fr_1fr_1fr_1fr_1rem]";
const sources = { all: "All tasks", network: "Network", personal: "My workloads" } as const;
const labels = { Pending: "Pending", Assigned: "Assigned", Executing: "Running", Completed: "Succeeded", Failed: "Failed" };
const tones = { Pending: "muted", Assigned: "active", Executing: "active", Completed: "online", Failed: "failed" } as const;
const secondary = "mt-0.5 block text-xs text-slate-600 dark:text-slate-400";

interface SubtaskListProps {
  devices: ProviderDevice[];
  scope: string;
  deviceId?: string;
  pending: boolean;
  identified: boolean;
  source: TaskSource;
  onSourceChange: (value: TaskSource) => void;
}

export function SubtaskList({ devices, scope, deviceId, pending, identified, source, onSourceChange }: SubtaskListProps) {
  const [opened, setOpened] = useState<string>();
  const sharing = useSharing();
  const all = scope === "all";
  const resolved = all || !!deviceId;
  const query = useDeviceSubtasksQuery({ deviceId, source }, resolved);
  const rows = resolved ? query.data : undefined;
  const names = new Map(devices.map(pc => [pc.id, deviceName(pc)]));
  const loading = resolved ? query.isLoading : pending;
  const missingDevice = !resolved && (scope !== "this" || !identified);

  return <>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <div role="group" aria-label="Task source" className="flex max-w-full flex-wrap gap-0.5 rounded-xl border border-slate-200 bg-white p-1 dark:border-slate-700 dark:bg-slate-900">
        {(Object.keys(sources) as TaskSource[]).map(value =>
          <button key={value} type="button" aria-pressed={value === source}
            onClick={() => { setOpened(undefined); onSourceChange(value); }}
            className="flex-auto rounded-lg px-2 py-2 text-xs font-medium text-slate-600 hover:bg-slate-100 focus-visible:outline-2 focus-visible:outline-indigo-500 aria-pressed:bg-indigo-50 aria-pressed:font-semibold aria-pressed:text-indigo-700 @md:px-3 @md:text-sm dark:text-slate-300 dark:hover:bg-slate-800 dark:aria-pressed:bg-indigo-950 dark:aria-pressed:text-indigo-300">
            {sources[value]}
          </button>)}
      </div>
      {rows && <span className="text-sm text-slate-600 tabular-nums dark:text-slate-300" aria-live="polite">
        {rows.length.toLocaleString()}{query.hasNextPage && "+"} {rows.length === 1 ? "subtask" : "subtasks"}
      </span>}
    </div>
    {loading ? <LoadingText>Loading subtasks…</LoadingText> :
      resolved && query.isError && !rows ? <Message variant="danger">Unable to load subtasks.</Message> :
      !rows?.length ? <ListPanel>
        {missingDevice ? <EmptyState icon={Monitor}
          title={scope === "this" ? host.currentDevice + " couldn’t be identified" : "This device isn’t on your account"}
          description="Choose another device or see the history for all your devices.">
          <Link to="/tasks" className={detailLink}>View all {host.mobile || devices.some(d => d.deviceKind === "phone") ? "devices" : "PCs"}</Link>
        </EmptyState> : source !== "all" ? <EmptyState icon={ClipboardList}
          title={source === "personal" ? "No personal workloads" : "No network subtasks"}
          description="No subtasks match these filters. Try a different device or show all task sources.">
          <button type="button" className={detailLink} onClick={() => onSourceChange("all")}>Show all tasks</button>
        </EmptyState> : <EmptyState icon={ClipboardList}
          title={all ? "No subtasks yet" : "No subtasks on this device yet"}
          description="You’ll see progress and earnings here when your devices receive work.">
          {sharing.visible && <Link to="/" className={detailLink}>Manage sharing on the Dashboard</Link>}
        </EmptyState>}
      </ListPanel> :
      <ListPanel>
        <div aria-hidden className={`${rowHeading} ${columns}`}>
          <span>Subtask</span><span>Device</span><span>Progress</span><span className="text-right">Earned</span>
        </div>
        {rows.map(row => {
          const pc = row.deviceId ? names.get(row.deviceId) ?? "PC " + row.deviceId.slice(0, 6).toUpperCase() : "—";
          return <ProviderRow key={row.id} columns={columns} open={opened === row.id}
            onToggle={() => setOpened(opened === row.id ? undefined : row.id)}
            summary={<Summary row={row} pc={pc} />}>
            <Details row={row} pc={pc} />
          </ProviderRow>;
        })}
      </ListPanel>}
    {resolved && <PageActions query={query} label="subtasks" />}
    <p className="text-xs leading-relaxed text-slate-600 dark:text-slate-400">
      Looking for work you sent to other providers? <Link to="/requests" className={detailLink}>View Requests</Link>
    </p>
  </>;
}

function Summary({ row, pc }: { row: ProviderSubtaskDto; pc: string }) {
  const kind = row.personal ? "Personal" : "Network";
  const amount = row.status === "Completed" && !row.personal ? taskCost(row.costUsd) : "—";
  const running = row.status === "Executing";
  const progress = Math.min(100, Math.max(0, Math.round(row.progress)));
  return <>
    <span className="min-w-0 [overflow-wrap:anywhere]">
      <span className="font-semibold">{row.taskType === "Train" ? "Training" : "Inference"}</span>
      <span className={secondary}>#{row.id.slice(0, 8)}<span className="hidden @[360px]:inline"> · </span>
        <span className="block @[360px]:inline">{formatUtcToLocal(row.createdAtUtc)}</span>
      </span>
      <span className={`${secondary} truncate @2xl:hidden`} title={pc}>{pc} · {kind}</span>
    </span>
    <span className="hidden min-w-0 [overflow-wrap:anywhere] @2xl:block">
      <span className="block truncate font-semibold" title={pc}>{pc}</span>
      <span className={secondary}>{kind}</span>
    </span>
    <span className="min-w-0 [overflow-wrap:anywhere]">
      <ProviderStatus tone={tones[row.status]}>{labels[row.status]}{running && ` · ${progress}%`}</ProviderStatus>
      {running
        ? <ProgressBar label="Task progress" value={progress} className="mt-1.5 h-1.5 max-w-36" />
        : <span className={secondary}>{formatDuration(row.durationSeconds)}</span>}
      {amount !== "—" && <span className="mt-1 block text-xs font-semibold tabular-nums @2xl:hidden">{amount}</span>}
    </span>
    <span className="hidden text-right font-semibold tabular-nums [overflow-wrap:anywhere] @2xl:block">{amount}</span>
  </>;
}

function Details({ row, pc }: { row: ProviderSubtaskDto; pc: string }) {
  const ended = row.completedAtUtc ?? row.failedAtUtc;
  const resources = describeRequirements(row.resourceRequirements);
  const values = [
    ["Executed on", pc],
    ["Subtask ID", row.id],
    ["Queued", formatUtcToLocalFull(row.createdAtUtc)],
    ["Started", row.startedAtUtc && formatUtcToLocalFull(row.startedAtUtc)],
    [row.failedAtUtc ? "Failed" : "Completed", ended && formatUtcToLocalFull(ended)],
    ["Duration", row.durationSeconds != null && formatDuration(row.durationSeconds)],
    ["Requirements", resources],
    [row.status === "Completed" ? "Earnings" : "Estimated earnings",
      row.personal ? "Personal workload" : row.status === "Completed" ? taskCost(row.costUsd) :
        row.estimatedEarnings != null && taskCost(row.estimatedEarnings)],
  ];
  return <dl className="space-y-2">
    {values.map(([label, value]) => value && <div key={String(label)}
      className="grid gap-1 @md:grid-cols-[10rem_1fr] @md:gap-4">
      <dt className="text-slate-600 dark:text-slate-400">{label}</dt>
      <dd className="min-w-0 font-medium [overflow-wrap:anywhere]">{value}</dd>
    </div>)}
  </dl>;
}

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
