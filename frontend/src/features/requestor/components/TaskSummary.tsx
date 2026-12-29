import { host } from "../../../shared/host";
import { Message } from "../../../shared/components/Message";
import { useState } from "react";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { useQuery } from "@tanstack/react-query";
import { useAuthStore } from "../../auth/stores/authStore";
import { getTask } from "../api";
import { artifactName, languageModel } from "../artifacts";
import { useTaskActivity } from "../queries/useTaskActivity";
import { activityPercent, progressPercent } from "../taskActivity";
import { hasFinished } from "../taskStatus";
import { RequestorTaskType, type AdapterSource, type RequestorTaskDto, type SubtaskDto } from "../types";
import { adapterSource, languageReport, livePercent } from "../workResults";
import type { Mode } from "../requestDraft";
import { ArtifactDownload } from "./ArtifactDownload";
import { Payload } from "./Payload";
import { hintStyle, primaryButton, secondaryButton } from "./request/formStyles";

interface TaskSummaryProps {
  task: RequestorTaskDto;
  rows: SubtaskDto[];
  parts: number;
  onResume?: (source: AdapterSource, mode: Mode) => void;
}

function LossTrend({ values }: { values: number[] }) {
  if (!values.length) return null;
  const min = Math.min(...values);
  const max = Math.max(...values);
  const points = values.map((value, index) => {
    const x = 1 + 138 * index / (values.length - 1 || 1);
    const y = min === max ? 17 : 32 - 30 * (value - min) / (max - min);
    return `${x},${y}`;
  }).join(" ");
  return (
    <div className="flex flex-wrap items-center gap-3 text-sm text-slate-700 dark:text-slate-200">
      {values.length > 2 && <svg viewBox="0 0 140 34" className="h-9 w-36 text-indigo-600 dark:text-indigo-400"
        role="img" aria-label={`Loss over the last ${values.length} updates, ranging from ${min.toPrecision(4)} to ${max.toPrecision(4)}`}>
        <polyline points={points} fill="none" stroke="currentColor" strokeWidth="2" strokeLinejoin="round" />
      </svg>}
      <span className="tabular-nums">Loss {values.at(-1)?.toPrecision(5)}</span>
      {values.length > 1 && <span className={hintStyle}>from {values[0].toPrecision(5)}</span>}
    </div>
  );
}

function Sources({ taskId }: { taskId: string }) {
  const account = useAuthStore(state => state.user?.id) ?? "";
  const [open, setOpen] = useState(false);
  const detail = useQuery({
    queryKey: ["requestor", "sources", account, taskId],
    queryFn: ({ signal }) => getTask(taskId, signal),
    enabled: open && !!account,
    staleTime: 60_000,
    gcTime: 0,
  });
  const task = detail.data;
  return (
    <details onToggle={event => setOpen(event.currentTarget.open)}>
      <summary className="w-fit cursor-pointer text-sm font-medium text-indigo-600 dark:text-indigo-300">Model and inputs</summary>
      {open && <div className="mt-2 flex flex-wrap items-baseline gap-4">
        {detail.isLoading && <p className={hintStyle}>Loading files…</p>}
        {detail.isError && <Message variant="danger" compact>Couldn’t load files. <button type="button" className="underline" onClick={() => void detail.refetch()}>Try again</button></Message>}
        {task?.modelUrl && <ArtifactDownload reference={task.modelUrl} label={artifactName(task.modelUrl)} />}
        {task?.optimizerModelUrl && <ArtifactDownload reference={task.optimizerModelUrl} label="Optimizer" />}
        {task?.checkpointUrl && <ArtifactDownload reference={task.checkpointUrl} label="Initial checkpoint" />}
        {task?.evalModelUrl && <ArtifactDownload reference={task.evalModelUrl} label="Evaluation model" />}
        {task?.inference?.bindings.map(input =>
          input.fileUrl ? <ArtifactDownload key={input.tensorName} reference={input.fileUrl} label={input.tensorName} /> :
          input.payload != null ? <Payload key={input.tensorName} text={input.payload} label={input.tensorName} /> :
          <span key={input.tensorName} className={hintStyle}>{input.tensorName} ({input.payloadType})</span>)}
      </div>}
    </details>
  );
}

export function TaskSummary({ task, rows, parts, onResume }: TaskSummaryProps) {
  const live = useTaskActivity(task.id);
  const language = languageModel(task.modelUrl);
  const isTraining = task.type === RequestorTaskType.Train;
  const active = !hasFinished(task.status);
  const report = active ? live?.language : undefined;
  const leader = language ? rows.find(row => row.executionSpec?.language?.index === 0 && row.status !== "Failed") : undefined;
  const result = leader && languageReport(leader);
  const adapter = adapterSource(task, rows);
  const part = rows.find(row => row.executionSpec?.trainingRound);
  const current = part?.executionSpec?.trainingRound;
  const currentRows = current && rows.filter(row => row.executionSpec?.trainingRound?.index === current.index);
  const sync = currentRows?.find(row => row.executionSpec?.runMode === "training-aggregate");
  const count = part?.executionSpec?.trainConfig?.distributed?.workerCount ?? part?.executionSpec?.shard?.count;
  const done = currentRows?.filter(row => row !== sync && row.status === "Completed").length ?? 0;
  const stages = leader?.executionSpec?.language?.count ?? rows.find(r => r.executionSpec?.language)?.executionSpec?.language?.count;
  const stageProgress = stages && stages === rows.length && rows.every(row => row.executionSpec?.language)
    ? rows.reduce((total, row) => total + progressPercent(row.progress), 0) / stages : undefined;
  const reported = active ? activityPercent(live, stages ?? task.subtasksCount) ?? stageProgress : undefined;
  const progress = progressPercent(livePercent(task, reported));

  const losses = language
    ? active ? live?.losses ?? [] : [result?.initialLoss, result?.loss].filter((n): n is number => n != null)
    : rows.flatMap(row => row.outputArtifacts.flatMap(output => {
        const metrics = output.training;
        return metrics && Number.isFinite(metrics.meanLoss) &&
          (metrics.shardIndex === -1 || !row.executionSpec?.trainingRound) ? [metrics] : [];
      })).sort((a, b) => a.roundIndex - b.roundIndex).slice(-64).map(metrics => metrics.meanLoss);

  return (
    <section className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        {language ? (
          <span className="text-sm font-medium text-slate-700 [overflow-wrap:anywhere] dark:text-slate-300">
            {language.model}{parts > 1 ? ` · ${parts} parallel parts` :
              task.modelUrl.endsWith("#pipeline") ? " · Hugging Face" :
              stages ? ` · ${stages} ${stages === 1 ? "stage" : "stages"}` : ""}
          </span>
        ) : <Sources taskId={task.id} />}
        <span className="flex items-center gap-2 text-sm tabular-nums text-slate-600 dark:text-slate-300">
          {active && <ProgressBar label="Overall progress" className="h-2 w-28" value={progress} />}
          {active ? `${progress}%` : task.status}
        </span>
      </div>
      {report && <p className={hintStyle}>
        {report.completed} / {report.total} {isTraining ? "training steps" : "tokens"}
        {isTraining && ` · Version ${report.version}`}
        {report.gradientNorm != null && ` · Gradient norm ${report.gradientNorm.toPrecision(4)}`}
      </p>}
      {current && <p className={hintStyle}>
        {current.isSynchronous ? "Synchronous SGD" : "Local SGD"} · Round {current.index + 1}
        {sync ? sync.status === "Completed" ? " · Weights synchronized" : sync.status === "Failed" ? "" : " · Synchronizing weights"
          : count && currentRows && currentRows.length >= count ? ` · ${done}/${count} workers finished` : ""}
      </p>}
      {sync?.status === "Failed" && <Message variant="danger" compact announce={false}>Synchronization failed. See the timeline for details.</Message>}
      {isTraining && <LossTrend values={losses} />}
      {!isTraining && report?.text != null && <Payload expanded text={report.text} label="Generating text" />}
      {host.canCreate && adapter && onResume && <div className="flex flex-wrap items-center gap-2">
        <button type="button" className={primaryButton} onClick={() => onResume(adapter, "inference")}>Use adapter</button>
        <button type="button" className={secondaryButton} onClick={() => onResume(adapter, "training")}>Continue training</button>
      </div>}
    </section>
  );
}
