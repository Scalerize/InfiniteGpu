import { InfinityIcon, ClipboardList, Send, Gauge, Wallet } from "lucide-react";
import { MeasurementTime } from "../../../shared/components/MeasurementTime";
import { taskCost } from "../../../shared/utils/taskDisplay";
import { MeasurementGrid } from "../../../shared/components/MeasurementGrid";
import { useRequestorIntakeQuery } from "../queries/useRequestorIntakeQuery";

export const RequestorIntakeCard = () => {
  const { data: intake, isLoading, isError } = useRequestorIntakeQuery();
  const fallback = isLoading ? "Collecting…" : "Unavailable";
  const count = (value: number | null | undefined) =>
    value != null && Number.isSafeInteger(value) && value >= 0 ? value.toLocaleString() : fallback;
  const earnings = intake?.providerEarningsUsd24h;
  const cards = [
    { icon: InfinityIcon, title: "Connected devices", value: count(intake?.connectedNodes),
      description: "Sharing compute now" },
    { icon: ClipboardList, title: "Completed", value: count(intake?.totalProvidedTasks),
      description: "Subtasks in the last 24 hours" },
    { icon: Send, title: "Waiting", value: count(intake?.availableTasks),
      description: "Subtasks ready for assignment or retry" },
    { icon: Gauge, title: "Throughput", value: count(intake?.completionCountLastHour),
      description: "Subtasks completed in the last hour" },
    { icon: Wallet, title: "Provider earnings",
      value: typeof earnings === "number" && Number.isFinite(earnings) && earnings >= 0 ? taskCost(earnings) : fallback,
      description: "USD paid across the network in the last 24 hours" },
  ];
  return (
    <div className="overflow-hidden rounded-xl bg-white shadow-sm ring-1 ring-slate-100 dark:bg-slate-900 dark:ring-slate-800">
      <div className="bg-gradient-to-br from-slate-900 via-indigo-900 to-indigo-700 px-6 py-5 text-indigo-50 dark:from-indigo-950 dark:via-slate-950 dark:to-slate-900">
        <span className="text-xs font-semibold uppercase tracking-wide text-indigo-200">Global network</span>
        <p className="mt-2 text-xl font-semibold text-white">Network activity</p>
        <p className="text-sm text-indigo-100">
          {isLoading ? "Checking network activity…" : intake
            ? <MeasurementTime value={intake.measuredAtUtc} /> : "Network measurements unavailable"}
        </p>
      </div>
      <div className="space-y-6 p-6">
        <div>
          <span className="text-xs font-semibold uppercase tracking-wide text-indigo-600 dark:text-indigo-300">
            Workload distribution
          </span>
          <h4 className="text-lg font-semibold text-slate-900 dark:text-slate-100">All providers</h4>
          <p className="text-sm text-slate-600 dark:text-slate-300">
            One request can run as several subtasks.
          </p>
        </div>
        <MeasurementGrid items={cards} loading={isLoading} failed={isError} hasData={!!intake} />
      </div>
    </div>
  );
};
