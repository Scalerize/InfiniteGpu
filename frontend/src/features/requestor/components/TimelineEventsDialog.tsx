import { Message } from "../../../shared/components/Message";
import { useMemo } from "react";
import { useSubtaskDetails } from "../queries/useTaskSubtasksQuery";
import { PageActions } from "../../../shared/components/PageActions";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { DialogShell } from "../../../shared/components/DialogShell";
import { DataTable } from "../../../shared/components/DataTable";
import type { SubtaskTimelineEventDto } from "../types";
import { getRelativeTime } from "../../../shared/utils/dateTime";
import { Clock, ScrollText } from "lucide-react";

interface TimelineEventsDialogProps {
  taskId: string;
  onDismiss: () => void;
  subtaskId: string;
}

const formatDate = (iso: string) => {
  return Number.isNaN(new Date(iso).getTime()) ? "—" : getRelativeTime(iso);
};

const formatMetadata = (metadata?: string | null) => {
  if (!metadata || metadata.length > 32768) return null;
  try {
    return JSON.stringify(JSON.parse(metadata), (key, value) => {
      if (/token|secret|password|credential|payload|prompt|apiKey|url|uri|authorization|signature|sas|^sig$/i.test(key))
        return undefined;
      if (typeof value === "string") return displayMessage(value, "Hidden");
      return value;
    }, 2);
  } catch {
    return null;
  }
};

export const TimelineEventsDialog = ({
  taskId,
  onDismiss,
  subtaskId,
}: TimelineEventsDialogProps) => {
  const query = useSubtaskDetails(taskId, subtaskId);
  const columns = useMemo(
    () => [
      {
        key: "timestamp",
        header: "Timestamp",
        render: (event: SubtaskTimelineEventDto) => (
          <div className="flex flex-col gap-0.5">
            <span className="text-sm font-medium text-slate-700 dark:text-slate-300">
              {formatDate(event.createdAtUtc)}
            </span>
            <span className="text-xs text-slate-400 dark:text-slate-500" title={event.createdAtUtc}>
              {new Date(event.createdAtUtc).toLocaleString()}
            </span>
          </div>
        ),
      },
      {
        key: "eventType",
        header: "Event Type",
        render: (event: SubtaskTimelineEventDto) => (
          <span className="inline-flex items-center gap-1.5 rounded-md border border-indigo-200 bg-indigo-50 px-2 py-1 text-xs font-medium text-indigo-700 dark:border-indigo-900/50 dark:bg-indigo-950/50 dark:text-indigo-400">
            <Clock className="h-3 w-3" />
            {event.eventType}
          </span>
        ),
      },
      {
        key: "message",
        header: "Message",
        render: (event: SubtaskTimelineEventDto) => (
          <div className="max-w-md">
            {/failed|failure|error|expired|rejected/i.test(event.eventType) ? (
              <Message variant="danger" compact announce={false}>{displayMessage(event.message, "Execution failed.")}</Message>
            ) : event.message ? (
              <span className="text-sm text-slate-700 dark:text-slate-300">{displayMessage(event.message, "Activity recorded.")}</span>
            ) : (
              <span className="text-xs text-slate-400 dark:text-slate-500">No message</span>
            )}
          </div>
        ),
      },
      {
        key: "metadata",
        header: "Metadata",
        render: (event: SubtaskTimelineEventDto) => {
          const formattedMetadata = formatMetadata(event.metadataJson);
          if (!formattedMetadata) {
            return <span className="text-xs text-slate-400">—</span>;
          }
          return (
            <details className="group">
              <summary className="cursor-pointer text-xs font-medium text-indigo-600 hover:text-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300">
                View metadata
              </summary>
              <pre className="mt-2 max-w-md overflow-x-auto rounded bg-slate-50 p-2 text-xs text-slate-700 dark:bg-slate-800 dark:text-slate-300">
                {formattedMetadata}
              </pre>
            </details>
          );
        },
      },
    ],
    []
  );

  return (
    <DialogShell
      open managedFocus
      onDismiss={onDismiss}
      closeLabel="Close timeline events dialog"
      badgeIcon={<ScrollText className="h-3.5 w-3.5" />}
      badgeLabel="Activity"
      title="Subtask timeline"
      helperText={<span className="select-text [overflow-wrap:anywhere]">{subtaskId}</span>}
      containerClassName="max-w-6xl"
    >
      <div className="overflow-hidden rounded-xl border border-slate-200 bg-white shadow-sm dark:border-slate-700 dark:bg-slate-900">
        <DataTable
          data={query.data?.timeline ?? []}
          columns={columns}
          keyExtractor={(event) => event.id}
          isLoading={query.isLoading}
          isError={query.isError && !query.data}
          emptyMessage="No timeline events recorded for this subtask"
          errorMessage="Unable to load timeline events"
        />
        <PageActions query={query} label="events" />
      </div>
    </DialogShell>
  );
};
