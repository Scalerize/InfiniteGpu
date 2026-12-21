import { Message } from "../../../shared/components/Message";
import { useMemo, useState } from "react";
import { ListTree, Receipt } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { DataTable } from "../../../shared/components/DataTable";
import { PageActions } from "../../../shared/components/PageActions";
import { taskCost } from "../../../shared/utils/taskDisplay";
import { getRelativeTime } from "../../../shared/utils/dateTime";
import { useTaskSubtasksQuery } from "../queries/useTaskSubtasksQuery";
import { useTaskActivity } from "../queries/useTaskActivity";
import type { AdapterSource, RequestorTaskDto, SubtaskDto } from "../types";
import type { Mode } from "../requestDraft";
import { languageReport, outputLabel, visibleOutputs, workLabel } from "../workResults";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { progressPercent } from "../taskActivity";
import { ArtifactDownload } from "./ArtifactDownload";
import { CombinedOutputs } from "./CombinedOutputs";
import { TimelineEventsDialog } from "./TimelineEventsDialog";
import { TaskSummary } from "./TaskSummary";
import { Payload } from "./Payload";
import { hintStyle } from "./request/formStyles";
import "./request-history.css";

interface SubtasksDialogProps {
  task: RequestorTaskDto;
  taskLabel: string;
  onDismiss: () => void;
  onResume: (adapter: AdapterSource, mode: Mode) => void;
}

const states = {
  Pending: "bg-amber-50 text-amber-700 dark:bg-amber-950/50 dark:text-amber-400",
  Assigned: "bg-sky-50 text-sky-700 dark:bg-sky-950/50 dark:text-sky-400",
  Executing: "bg-indigo-50 text-indigo-700 dark:bg-indigo-950/50 dark:text-indigo-400",
  Completed: "bg-emerald-50 text-emerald-700 dark:bg-emerald-950/50 dark:text-emerald-400",
  Failed: "bg-rose-50 text-rose-700 dark:bg-rose-950/50 dark:text-rose-400",
};

function StepState({ row }: { row: SubtaskDto }) {
  const snapshot = useTaskActivity(row.taskId);
  const progress = progressPercent(snapshot?.steps[row.id]?.percent ?? row.progress);
  return (
    <div className="space-y-2">
      <span className={`inline-flex items-center gap-1 text-nowrap rounded-full px-2.5 py-1 text-xs font-medium ${states[row.status]}`}>
        {row.status}{row.status === "Executing" && ` ${progress}%`}
      </span>
      {row.failureReason && <Message variant="danger" compact announce={false} className="max-w-52">
        {displayMessage(row.failureReason, "Execution failed. See the timeline for details.")}
      </Message>}
    </div>
  );
}

function Results({ row }: { row: SubtaskDto }) {
  const report = row.outputArtifacts.find(artifact => artifact.training)?.training;
  const stage = languageReport(row);
  const outputs = visibleOutputs(row);
  const files = outputs.filter(output => !row.executionSpec?.language || output.tensorName === "adapter");
  if (!files.length && !report && !stage) return <span className={hintStyle}>—</span>;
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
        if (output.fileUrl) return <ArtifactDownload key={key} reference={output.fileUrl} label={label} />;
        return output.payload != null ? <Payload key={key} label={label} text={output.payload} /> : null;
      })}
    </div>
  );
}

export function SubtasksDialog({ task, taskLabel, onDismiss, onResume }: SubtasksDialogProps) {
  const [detail, setDetail] = useState<string | null>(null);
  const query = useTaskSubtasksQuery(task.id);
  const rows = useMemo(() => {
    const current = query.data ?? [];
    if (!current[0]?.executionSpec?.language) return current;
    return [...current].sort((a, b) => (a.executionSpec?.language?.index ?? 0) - (b.executionSpec?.language?.index ?? 0));
  }, [query.data]);

  const columns = useMemo(() => [
    {
      key: "step", header: "Subtask", cellClassName: "request-title px-6 py-4 align-top",
      render: (row: SubtaskDto) => {
        const { title, detail } = workLabel(row);
        return (
          <div className="space-y-1 text-sm font-medium text-slate-800 [overflow-wrap:anywhere] dark:text-slate-100">
            <span>{title}</span>
            {detail && <p className={hintStyle}>{detail}</p>}
          </div>
        );
      },
    },
    { key: "state", header: "State", cellClassName: "request-state px-6 py-4 align-top", render: (row: SubtaskDto) => <StepState row={row} /> },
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
      key: "cost", header: "Charged", cellClassName: "request-cost px-6 py-4 align-top",
      render: (row: SubtaskDto) => <><span className="request-mobile-label">Charged</span>{taskCost(row.costUsd)}</>,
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
  ], []);

  return (
    <DialogShell open managedFocus onDismiss={onDismiss} closeLabel="Close subtasks dialog"
      badgeIcon={<Receipt className="h-3.5 w-3.5" />} badgeLabel="Subtasks"
      title={taskLabel} containerClassName="max-w-6xl" contentWrapperClassName="max-sm:space-y-4 max-sm:p-4">
      <TaskSummary task={task} rows={rows} onResume={onResume} />
      {task.status === "Completed" && !task.fillBindingsViaApi &&
        <CombinedOutputs key={task.id} taskId={task.id} rows={rows} />}
      <div className="request-history request-subtasks overflow-hidden rounded-xl border border-slate-200 bg-white dark:border-slate-700 dark:bg-slate-900">
        <DataTable data={rows} columns={columns} keyExtractor={row => row.id}
          isLoading={query.isLoading} isError={query.isError && !query.data}
          emptyMessage={task.fillBindingsViaApi ? "Waiting for API inputs." : "No subtasks yet."}
          errorMessage="Unable to load subtasks." />
        <PageActions query={query} label="subtasks" />
      </div>
      {detail && <TimelineEventsDialog taskId={task.id} subtaskId={detail} onDismiss={() => setDetail(null)} />}
    </DialogShell>
  );
}
