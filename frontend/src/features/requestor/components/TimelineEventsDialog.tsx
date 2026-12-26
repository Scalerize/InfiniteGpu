import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { useRef, useState } from "react";
import { useSubtaskDetails } from "../queries/useTaskSubtasksQuery";
import { PageActions } from "../../../shared/components/PageActions";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { DialogShell } from "../../../shared/components/DialogShell";
import type { SubtaskTimelineEventDto } from "../types";
import { getRelativeTime } from "../../../shared/utils/dateTime";
import { ArrowLeft, Check, Clock, Copy, ScrollText } from "lucide-react";

interface TimelineEventsDialogProps {
  taskId: string;
  onDismiss: () => void;
  subtaskId: string;
  nodeLabel?: string;
  assignment?: string;
}

const formatDate = (iso: string) => {
  return Number.isNaN(new Date(iso).getTime()) ? "—" : getRelativeTime(iso);
};

const formatMetadata = (metadata?: string | null) => {
  if (!metadata || metadata.length > 32768) return null;
  try {
    return JSON.stringify(JSON.parse(metadata), (key, value) => {
      if (/token|secret|password|credential|payload|prompt|api[\s_-]?key|url|uri|authorization|signature|sas|^sig$|bearer|cookie|headers|input(s)?$|^body$|^content$/i.test(key))
        return undefined;
      if (typeof value === "string") return displayMessage(value, "Hidden");
      return value;
    }, 2);
  } catch {
    return null;
  }
};

function Metadata({ event, goBack }: { event: SubtaskTimelineEventDto; goBack: () => void }) {
  const [json, setJson] = useState(false);
  const [copy, setCopy] = useState<"ready" | "done" | "failed">("ready");
  const content = formatMetadata(event.metadataJson);
  const value: unknown = content ? JSON.parse(content) : null;
  const fields: [string, unknown][] = value && typeof value === "object" ? Object.entries(value) :
    value == null ? [] : [["value", value]];
  const copyJson = async () => {
    if (!content) return;
    try {
      await navigator.clipboard.writeText(content);
      setCopy("done");
    } catch { setCopy("failed"); }
  };
  return <section aria-label="Event metadata" className="flex h-full min-h-0 min-w-0 flex-col overflow-hidden">
    <div className="flex flex-wrap items-center justify-between gap-2 border-b border-slate-200 px-4 py-3 dark:border-slate-700">
      <button type="button" className="flex items-center gap-1 text-xs font-medium text-indigo-600 md:hidden dark:text-indigo-300"
        onClick={goBack} data-back><ArrowLeft size={15} /> All events</button>
      <h3 className="font-semibold text-slate-800 dark:text-slate-100">Metadata</h3>
      {content && <div className="flex flex-wrap items-center gap-1">
        {["Fields", "JSON"].map((label, index) => <button key={label} type="button" aria-pressed={json === !!index}
          className="rounded-md px-2 py-1 text-xs font-medium text-slate-500 aria-pressed:bg-indigo-50 aria-pressed:text-indigo-700 dark:text-slate-300 dark:aria-pressed:bg-indigo-950 dark:aria-pressed:text-indigo-200"
          onClick={() => setJson(!!index)}>{label}</button>)}
        <button type="button" aria-label="Copy filtered metadata" title="Copy filtered metadata" onClick={copyJson}
          className="rounded p-1.5 hover:bg-slate-100 dark:hover:bg-slate-700">{copy === "done" ? <Check size={15} /> : <Copy size={15} />}</button>
      </div>}
    </div>
    <div className="min-h-0 flex-1 space-y-3 overflow-y-auto p-4 text-sm select-text [overflow-wrap:anywhere]">
      <p className="text-xs text-slate-500 dark:text-slate-400">{event.eventType} · <time dateTime={event.createdAtUtc}>{new Date(event.createdAtUtc).toLocaleString()}</time></p>
      {copy !== "ready" && <span role="status" className="text-xs">{copy === "done" ? "Copied" : "Select the JSON to copy it manually."}</span>}
      {!fields.length ? <p className="text-slate-500 dark:text-slate-400">No public metadata for this event.</p> :
        json ? <pre className="rounded-lg bg-slate-950 p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap text-slate-100">{content}</pre> :
        <dl className="divide-y divide-slate-100 dark:divide-slate-800">{fields.map(([name, item]) =>
          <div className="grid gap-1 py-2 lg:grid-cols-[40%_1fr]" key={name}>
            <dt className="font-medium text-slate-500 dark:text-slate-400">{name.replace(/([a-z])([A-Z])/g, "$1 $2").replace(/_/g, " ")}</dt>
            <dd className="min-w-0 font-mono text-xs leading-5 whitespace-pre-wrap text-slate-800 dark:text-slate-100">{typeof item === "string" ? item : JSON.stringify(item, null, 2)}</dd>
          </div>)}</dl>}
    </div>
  </section>;
}

export function TimelineEventsDialog({ taskId, onDismiss, subtaskId, nodeLabel, assignment }: TimelineEventsDialogProps) {
  const query = useSubtaskDetails(taskId, subtaskId);
  const [selected, setSelected] = useState<string>();
  const [showDetails, setShowDetails] = useState(false);
  const opener = useRef<HTMLButtonElement | null>(null);
  const inspector = useRef<HTMLDivElement>(null);
  const events = query.data?.timeline ?? [];
  const current = events.find(x => x.id === selected) ?? events[0];
  const goBack = () => {
    setShowDetails(false);
    requestAnimationFrame(() => opener.current?.focus({ preventScroll: true }));
  };

  return <DialogShell open managedFocus pinnedTitle onDismiss={onDismiss} closeLabel="Close timeline events dialog"
    badgeIcon={<ScrollText className="h-3.5 w-3.5" />} badgeLabel={nodeLabel ?? "Activity"} title="Subtask timeline"
    helperText={<span className="select-text [overflow-wrap:anywhere]">
      {assignment && <span className="block font-medium text-slate-700 dark:text-slate-200">{assignment}</span>}
      {subtaskId}
    </span>}
    containerClassName="!max-w-6xl" contentWrapperClassName="max-sm:!p-4 max-sm:!space-y-4">
    <div className="grid h-[min(57dvh,33rem)] min-h-48 grid-cols-1 grid-rows-1 overflow-hidden rounded-xl border border-slate-200 text-sm text-slate-700 md:grid-cols-[52%_48%] dark:border-slate-700 dark:text-slate-200">
      <div className={`min-h-0 min-w-0 overflow-y-auto md:block md:border-r md:border-slate-200 dark:md:border-slate-700 ${showDetails ? "hidden" : ""}`}>
        {query.isLoading && <LoadingText className="p-5">Loading events…</LoadingText>}
        {query.isError && !query.data && <Message variant="danger">Unable to load timeline events.</Message>}
        {!events.length && query.isSuccess && <p className="p-5">No timeline events recorded for this subtask.</p>}
        <ol className="divide-y divide-slate-100 dark:divide-slate-800">
          {events.map(event => <li key={event.id}>
            <button type="button" aria-current={current?.id === event.id} onClick={click => {
              opener.current = click.currentTarget;
              setSelected(event.id);
              setShowDetails(true);
              requestAnimationFrame(() => inspector.current?.querySelector<HTMLButtonElement>("[data-back]")?.focus({ preventScroll: true }));
            }}
              className="w-full space-y-1.5 border-l-[3px] border-transparent px-4 py-3 text-left [overflow-wrap:anywhere] hover:bg-slate-50 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-indigo-600 aria-[current=true]:border-indigo-500 aria-[current=true]:bg-indigo-50 dark:hover:bg-slate-800 dark:aria-[current=true]:bg-indigo-950/50">
              <span className="flex flex-wrap items-center justify-between gap-1">
                <span className="inline-flex items-center gap-1.5 font-semibold text-slate-800 dark:text-slate-100">
                  <Clock size={14} className="shrink-0 text-indigo-500" />{event.eventType}
                </span>
                <time dateTime={event.createdAtUtc} className="text-xs text-slate-500 dark:text-slate-400">{formatDate(event.createdAtUtc)}</time>
              </span>
              {event.message && <span className={/failed|failure|error|expired|rejected/i.test(event.eventType)
                ? "block text-rose-700 dark:text-rose-300" : "block"}>{displayMessage(event.message, "Activity recorded.")}</span>}
              {event.metadataJson && <span className="text-xs text-indigo-600 dark:text-indigo-300">View metadata</span>}
            </button>
          </li>)}
        </ol>
        <PageActions query={query} label="events" />
      </div>
      <div ref={inspector} className={`min-h-0 min-w-0 md:block ${showDetails ? "" : "hidden"}`}>
        {current ? <Metadata event={current} key={current.id} goBack={goBack} /> :
          <p className="p-5 text-slate-500 dark:text-slate-400">Select an event to inspect its metadata.</p>}
      </div>
    </div>
  </DialogShell>;
}
