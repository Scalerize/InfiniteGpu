import { useId, useState } from "react";
import { ChevronDown, Globe } from "lucide-react";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { MeasurementTime } from "../../../shared/components/MeasurementTime";
import { Message } from "../../../shared/components/Message";
import { taskCost } from "../../../shared/utils/taskDisplay";
import { useRequestorIntakeQuery } from "../queries/useRequestorIntakeQuery";

export function RequestorIntakeCard() {
  const [expanded, setExpanded] = useState(false);
  const details = useId();
  const { data: intake, isLoading, isError, refetch } = useRequestorIntakeQuery();
  const fallback = isLoading ? "Collecting…" : "Unavailable";
  const count = (value: number | null | undefined) =>
    value != null && Number.isSafeInteger(value) && value >= 0 ? value.toLocaleString() : fallback;
  const earnings = intake?.providerEarningsUsd24h;
  const hasEarnings = typeof earnings === "number" && Number.isFinite(earnings) && earnings >= 0;
  const metrics = [
    { label: "Connected devices", value: count(intake?.connectedNodes) },
    { label: "Waiting", value: count(intake?.availableTasks) },
    { label: "Completed · 1h", value: count(intake?.completionCountLastHour) },
    { label: "Completed · 24h", value: count(intake?.totalProvidedTasks) },
  ];
  const hasStats = hasEarnings || metrics.some(metric => metric.value !== fallback);

  if (!isLoading && !hasStats) return <section aria-labelledby="network-heading" className="space-y-4">
    <h3 id="network-heading" className="text-lg font-semibold">Global network</h3>
    {isError ? <Message variant="danger" compact>
      Couldn’t load network measurements.{" "}
      <button type="button" className="font-semibold underline" onClick={() => void refetch()}>Retry</button>
    </Message> : <ListPanel>
      <EmptyState compact icon={Globe} title="No network statistics yet"
        description="Connected devices and completed subtasks will appear here when the network reports them." />
    </ListPanel>}
  </section>;

  return <section aria-labelledby="network-heading" className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 id="network-heading" className="text-lg font-semibold">Global network</h3>
      <button type="button" className="inline-flex items-center gap-1 rounded py-1 text-sm font-semibold text-indigo-700 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 dark:text-indigo-300"
        aria-expanded={expanded} aria-controls={details} onClick={() => setExpanded(!expanded)}>
        {expanded ? "Show less" : "More details"}
        <ChevronDown size={16} aria-hidden className={expanded ? "rotate-180" : ""} />
      </button>
    </div>
    {isError && <Message variant="warning" compact>
      Couldn’t refresh. Showing the last available measurements.
    </Message>}
    <dl className="grid grid-cols-2 gap-4 @2xl:grid-cols-4" aria-busy={isLoading}>
      {metrics.map(({ label, value }) =>
        <div key={label} className="min-w-0 border-l-2 border-slate-300 pl-3 first:border-indigo-600 dark:border-slate-700 dark:first:border-indigo-400">
          <dt className="text-[13px] text-slate-600 dark:text-slate-300">{label}</dt>
          <dd className={`mt-1 font-semibold tabular-nums [overflow-wrap:anywhere] ${value === fallback ? "text-sm" : "text-xl"}`}>{value}</dd>
        </div>)}
    </dl>
    <div id={details} hidden={!expanded} className="space-y-1 rounded-lg bg-white px-4 py-3 text-sm text-slate-600 dark:bg-slate-900 dark:text-slate-300">
      <p>Provider earnings in the last 24 hours{" "}
        <strong className="font-semibold text-slate-900 tabular-nums dark:text-white">
          {hasEarnings ? taskCost(earnings) : fallback}
        </strong>
      </p>
      <p>One request can run as several subtasks. Waiting includes retries.</p>
      <p className="text-xs">{isLoading ? "Checking network activity…" : intake
        ? <>Last updated <MeasurementTime value={intake.measuredAtUtc} /></> : "Network measurements unavailable"}</p>
    </div>
  </section>;
}
