import { type ReactNode, useMemo, useState } from "react";
import { GitFork, List, ListTree, Receipt, TriangleAlert } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { DataTable } from "../../../shared/components/DataTable";
import { PageActions } from "../../../shared/components/PageActions";
import { taskCost } from "../../../shared/utils/taskDisplay";
import { getRelativeTime } from "../../../shared/utils/dateTime";
import { useTaskSubtasksQuery } from "../queries/useTaskSubtasksQuery";
import { useTaskActivity } from "../queries/useTaskActivity";
import type { AdapterSource, RequestorTaskDto, SubtaskDto } from "../types";
import type { Mode } from "../requestDraft";
import { languageReport, outputLabel, visibleOutputs } from "../workResults";
import { useTaskEvidence } from "../queries/useTaskEvidence";
import { decoderDetail, graphLayout, type PlacedNode } from "../subtaskGraph";
import { ExecutionEdges, ExecutionNodeCell } from "./ExecutionGraph";
import { TaskReceiptPanel } from "./TaskReceiptPanel";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { progressPercent } from "../taskActivity";
import { ArtifactDownload } from "./ArtifactDownload";
import { ArtifactPreview } from "./ArtifactPreview";
import { FinalResults } from "./FinalResults";
import { TimelineEventsDialog } from "./TimelineEventsDialog";
import { TaskSummary } from "./TaskSummary";
import { Payload } from "./Payload";
import { hintStyle } from "./request/formStyles";
import "./request-history.css";

interface SubtasksDialogProps {
  task?: RequestorTaskDto;
  taskLabel: string;
  onDismiss: () => void;
  onResume?: (adapter: AdapterSource, mode: Mode) => void;
  fallback?: ReactNode;
  stacked?: boolean;
}

const states = {
  Pending: "bg-amber-50 text-amber-700 dark:bg-amber-950/50 dark:text-amber-400",
  Assigned: "bg-sky-50 text-sky-700 dark:bg-sky-950/50 dark:text-sky-400",
  Executing: "bg-indigo-50 text-indigo-700 dark:bg-indigo-950/50 dark:text-indigo-400",
  Completed: "bg-emerald-50 text-emerald-700 dark:bg-emerald-950/50 dark:text-emerald-400",
  Failed: "bg-rose-50 text-rose-700 dark:bg-rose-950/50 dark:text-rose-400",
};

function StepState({ row, node }: { row: SubtaskDto; node?: PlacedNode }) {
  const snapshot = useTaskActivity(row.taskId);
  const progress = progressPercent(snapshot?.steps[row.id]?.percent ?? row.progress);
  const stopped = node?.incident && node.incident !== "Error" ? node.incident : null;
  return (
    <div className="space-y-2">
      <span className={`inline-flex items-center gap-1 text-nowrap rounded-full px-2.5 py-1 text-xs font-medium ${stopped
        ? "bg-slate-100 text-slate-700 dark:bg-slate-800 dark:text-slate-300" : states[row.status]}`}>
        {stopped ?? row.status}{row.status === "Executing" && ` ${progress}%`}
      </span>
      {row.failureReason && <p className={`max-w-52 text-left [overflow-wrap:anywhere] ${hintStyle}`}>
        {displayMessage(row.failureReason, stopped ?? "Execution failed. See the timeline for details.")}
      </p>}
    </div>
  );
}

function Results({ row }: { row: SubtaskDto }) {
  const report = row.outputArtifacts.find(artifact => artifact.training)?.training;
  const stage = languageReport(row);
  const outputs = visibleOutputs(row);
  const files = outputs.filter(output => !row.executionSpec?.language || output.tensorName === "adapter");
  if (!files.length && !report && !stage) return <span className={hintStyle} data-empty-result>—</span>;
  return (
    <div className="min-w-32 space-y-1">
      {report && <p className={hintStyle}>{report.sampleCount.toLocaleString()} samples · Loss {report.meanLoss.toPrecision(4)}</p>}
      {stage && <p className={hintStyle}>
        {stage.version != null && `Version ${stage.version}`}
        {stage.sentBytes != null && ` · ${(stage.sentBytes / 1048576).toFixed(2)} MiB sent`}
      </p>}
      {files.map((output, index) => {
        const label = outputLabel(output, row);
        const key = `${index}-${output.tensorName}`;
        if (output.fileUrl) return <div key={key} className="space-y-1">
          <ArtifactDownload reference={output.fileUrl} label={label} />
          <ArtifactPreview reference={output.fileUrl} label={label} checksum={output.sha256} />
        </div>;
        return output.payload != null ? <Payload key={key} label={label} text={output.payload} /> : null;
      })}
    </div>
  );
}

export function SubtasksDialog({ task, taskLabel, onDismiss, onResume, fallback, stacked }: SubtasksDialogProps) {
  return (
    <DialogShell open managedFocus pinnedTitle onDismiss={onDismiss} closeLabel="Close subtasks dialog"
      badgeIcon={<Receipt className="h-3.5 w-3.5" />} badgeLabel="Subtasks"
      overlayClassName={stacked ? "!bg-slate-950/40 !backdrop-blur-none dark:!bg-slate-950/65" : undefined}
      title={taskLabel} containerClassName="max-w-6xl" contentWrapperClassName="max-sm:space-y-4 max-sm:p-4">
      {task ? <SubtasksContent task={task} onResume={onResume} /> : fallback}
    </DialogShell>
  );
}

function SubtasksContent({ task, onResume }: { task: RequestorTaskDto; onResume: SubtasksDialogProps["onResume"] }) {
  const [detail, setDetail] = useState<string | null>(null);
  const query = useTaskSubtasksQuery(task.id);
  const [list, setList] = useState(false);
  const { graph, receipt } = useTaskEvidence(task);
  const plan = useMemo(() => graphLayout(graph.data?.nodes ?? [], query.data ?? []), [graph.data, query.data]);
  const rows = plan.ordered;
  const showGraph = !list && plan.byId.size > 0;
  const errors = [...plan.byId.values()].filter(node => node.incident === "Error");
  const current = detail ? plan.byId.get(detail) : undefined;

  const columns = useMemo(() => [
    {
      key: "step", header: "Subtask", cellClassName: "request-title px-6 py-4 align-top",
      render: (row: SubtaskDto) => <ExecutionNodeCell row={row} open={() => setDetail(row.id)} plan={plan} graph={showGraph} />,
    },
    { key: "state", header: "State", cellClassName: "request-state px-6 py-4 align-top", render: (row: SubtaskDto) => <StepState row={row} node={plan.byId.get(row.id)} /> },
    { key: "results", header: "Outputs", cellClassName: "request-model px-6 py-4 align-top", render: (row: SubtaskDto) => <Results row={row} /> },
    {
      key: "started", header: "Started", cellClassName: "request-duration px-6 py-4 align-top",
      render: (row: SubtaskDto) => <>
        <span className="request-mobile-label">Started</span>
        {row.startedAtUtc
          ? <time className="text-nowrap" dateTime={row.startedAtUtc} title={row.startedAtUtc}>{getRelativeTime(row.startedAtUtc)}</time>
          : "—"}
      </>,
    },
    {
      key: "cost", header: task.personal ? "Cost" : "Charged", cellClassName: "request-cost px-6 py-4 align-top",
      render: (row: SubtaskDto) => task.personal ? "No charge" :
        <><span className="request-mobile-label">Charged</span>{taskCost(row.costUsd)}</>,
    },
    {
      key: "events", header: "Activity", cellClassName: "request-actions px-6 py-4 align-top",
      render: (row: SubtaskDto) => (
        <button type="button" onClick={() => setDetail(row.id)}
          className="inline-flex items-center gap-1.5 rounded-md border border-slate-200 bg-slate-50 px-2 py-1 text-xs font-medium text-slate-600 hover:bg-indigo-50 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-300 dark:hover:bg-indigo-950/30">
          <ListTree className="h-3 w-3 text-indigo-500 dark:text-indigo-400" /> Timeline
        </button>
      ),
    },
  ], [plan, showGraph, task.personal]);

  return (
    <>
      <TaskSummary task={task} parts={plan.parts} rows={rows.filter(row => !plan.byId.get(row.id)?.replacedBy)} onResume={onResume} />
      {task.status === "Completed" && <FinalResults key={task.id} taskId={task.id} />}
      {receipt.data?.lines && <TaskReceiptPanel receipt={receipt.data} plan={plan} personal={task.personal} mixed={task.mixed} />}
      {plan.byId.size > 0 && <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold text-slate-800 dark:text-slate-100">
          {plan.byId.size} {plan.byId.size === 1 ? "subtask" : "subtasks"} · {graph.data?.devices} {graph.data?.devices === 1 ? "PC" : "PCs"}
        </h3>
        <div role="group" aria-label="Subtask view" className="flex gap-1 rounded-lg bg-slate-100 p-1 dark:bg-slate-800">
          {[{ Icon: GitFork, label: "Graph", value: false }, { Icon: List, label: "List", value: true }].map(({ Icon, label, value }) =>
            <button type="button" key={label} aria-pressed={list === value} onClick={() => setList(value)}
              className="flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium text-slate-600 aria-pressed:bg-white aria-pressed:text-indigo-700 aria-pressed:shadow-sm dark:text-slate-300 dark:aria-pressed:bg-slate-700 dark:aria-pressed:text-indigo-200">
              <Icon size={14} /> {label}
            </button>)}
        </div>
        {plan.parts > 1 && <p className={`basis-full ${hintStyle}`}>
          Each PC works on a different part of the same layers.{plan.sectioned && " Large parts load in sections."}
        </p>}
      </div>}
      {!!errors.length && <section aria-label="Failed attempts"
        className="flex flex-wrap items-center gap-x-3 gap-y-2 rounded-xl bg-slate-50 px-4 py-3 text-xs text-slate-700 dark:bg-slate-800/60 dark:text-slate-300">
        <h4 className="flex items-center gap-2 font-semibold"><TriangleAlert size={15} className="text-rose-600 dark:text-rose-400" />
          {errors.length} failed {errors.length === 1 ? "attempt" : "attempts"}
        </h4>
        {task.status === "Completed" && <span>Completed after retry</span>}
        <div className="flex max-h-24 flex-wrap gap-1.5 overflow-auto">
          {errors.map(node => <button key={node.subtaskId} type="button" onClick={() => setDetail(node.subtaskId)}
            aria-label={`View failed attempt S${node.ordinal} · ${node.pc ?? "No PC recorded"}`}
            className="inline-flex items-center gap-1.5 rounded-md border border-slate-200 bg-white px-2 py-1.5 font-medium text-indigo-700 hover:underline dark:border-slate-700 dark:bg-slate-900 dark:text-indigo-300">
            S{node.ordinal} · {node.pc ?? "No PC recorded"} <ListTree size={13} />
          </button>)}
        </div>
      </section>}
      {graph.isError && !graph.data && <p className={hintStyle}>PC assignments are unavailable. Showing subtask details.</p>}
      <div className="request-subtasks overflow-hidden rounded-xl border border-slate-200 bg-white dark:border-slate-700 dark:bg-slate-900">
        <div className={showGraph ? "graph-stage relative" : undefined}>
        <DataTable data={rows} columns={columns} keyExtractor={row => row.id}
          isLoading={query.isLoading} isError={query.isError && !query.data}
          emptyMessage={task.fillBindingsViaApi ? "Waiting for API inputs." : "No subtasks yet."}
          errorMessage="Unable to load subtasks." />
        {showGraph && <ExecutionEdges plan={plan} />}
        </div>
        <PageActions query={query} label="subtasks" />
      </div>
      {detail && <TimelineEventsDialog taskId={task.id} subtaskId={detail} onDismiss={() => setDetail(null)}
        assignment={decoderDetail(current?.decoder)}
        nodeLabel={current && [`S${current.ordinal}`, current.pc, current.incident].filter(Boolean).join(" · ")} />}
    </>
  );
}
