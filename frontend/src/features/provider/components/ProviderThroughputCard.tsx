import { useSharing } from "../queries/useSharing";
import { SharingControls } from "./SharingControls";
import { useQuery } from "@tanstack/react-query";
import { Activity, BrainCircuit, Cpu, HardDrive, MemoryStick, Wifi } from "lucide-react";
import { DesktopBridge, type HardwareMetrics } from "../../../shared/services/DesktopBridge";
import { MeasurementTime } from "../../../shared/components/MeasurementTime";
import { MeasurementGrid } from "../../../shared/components/MeasurementGrid";

const physicalQuantity = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });

function format(value: number | null | undefined, unit: string) {
  if (value == null) return;
  return `${value > 0 && value < 0.01 ? "<0.01" : physicalQuantity.format(value)} ${unit}`;
}

function measuredDevice(metrics: HardwareMetrics | undefined, loading: boolean) {
  const unknown = loading ? "Collecting…" : "Unavailable";
  const helper = (...items: (string | undefined)[]) => items.filter(Boolean).join(" · ");
  const capacity = (free?: number | null, total?: number | null) => ({
    value: format(free, "GiB free") ?? format(total, "GiB total") ?? unknown,
    description: free != null ? format(total, "GiB total") ?? "" : total != null ? "Free space unavailable" : "",
  });
  const benchmark = (value?: number | null) => format(value, "GFLOP/s") ??
    (loading ? undefined : "FP32 unavailable");
  const download = format(metrics?.networkDownlinkMbps, "Mbps down");
  const upload = format(metrics?.networkUplinkMbps, "Mbps up");
  const latency = format(metrics?.networkLatencyMs, "ms to API");
  return [
    { icon: Cpu, title: "CPU",
      value: format(metrics?.cpuCores, metrics?.cpuCores === 1 ? "core" : "cores") ?? unknown,
      description: helper(format(metrics?.cpuFrequencyGhz, "GHz max"), benchmark(metrics?.cpuGflops)) },
    { icon: Activity, title: "GPU",
      value: metrics?.gpuName ?? metrics?.gpuVendor ?? unknown,
      description: helper(format(metrics?.videoMemoryAvailable, "GiB free"),
        format(metrics?.videoMemoryBudgetGb, "GiB budget"), benchmark(metrics?.gpuGflops)) },
    ...(metrics?.npuName && metrics.npuProvider ? [{
      icon: BrainCircuit, title: "NPU", value: metrics.npuName,
      description: helper(metrics.npuProvider.replace(/ExecutionProvider$/, ""), benchmark(metrics.npuGflops)),
    }] : []),
    { icon: MemoryStick, title: "Memory", ...capacity(metrics?.memoryAvailableGb, metrics?.memoryTotalGb) },
    { icon: Wifi, title: "Network", value: download ?? upload ?? latency ?? unknown,
      description: loading ? "" : helper(
        download ? upload ?? "Upload unavailable" : upload ? "Download unavailable" : latency ? "Transfer rate unavailable" : undefined,
        download || upload ? latency ?? "Latency unavailable" : undefined) },
    { icon: HardDrive, title: "Storage", ...capacity(metrics?.storageFreeGb, metrics?.storageTotalGb) },
  ];
}

export const ProviderThroughputCard = () => {
  const { data: metrics, isLoading, isError } = useQuery({
    queryKey: ["hardware", "measurements"],
    queryFn: () => DesktopBridge.getHardwareMetrics(),
    enabled: DesktopBridge.isAvailable(),
    refetchInterval: 60_000,
    staleTime: 60_000,
    refetchOnWindowFocus: true,
    networkMode: "always",
    retry: false,
  });
  const stats = measuredDevice(metrics, isLoading);
  const { status: sharing } = useSharing();

  return (
    <div className="overflow-hidden rounded-xl bg-white shadow-sm ring-1 ring-slate-100 dark:bg-slate-900 dark:ring-slate-800">
      <div className="bg-gradient-to-br from-indigo-500 via-indigo-600 to-indigo-700 px-6 py-5 text-indigo-50 dark:from-indigo-600 dark:via-indigo-700 dark:to-indigo-800">
        <div className="flex flex-col gap-4 sm:flex-row sm:items-end sm:justify-between">
          <div>
            <span className="text-xs font-semibold uppercase tracking-wide text-indigo-200">
              This PC · Session subtasks
            </span>
            <p className="mt-2 text-xl font-semibold text-white">
              {sharing ? `${sharing.completedLastHour.toLocaleString()} completed in the last hour` : "Device sharing"}
            </p>
            <p className="text-sm text-indigo-100">
              {sharing?.enabled
                ? sharing.connected
                  ? sharing.direct ? "Sharing · Direct connections allowed" : "Sharing · Connected"
                  : sharing.capacity.ready ? "Connecting to the network…" : "Waiting for free memory or disk space…"
                : sharing?.signedIn ? "Sharing is off on this PC."
                : sharing ? "Waiting for Windows to confirm your sign-in…" : "Manage sharing in the latest Windows app."}
            </p>
          </div>
          <SharingControls dashboard />
        </div>
      </div>

      <div className="space-y-6 p-6">
        <div className="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between">
          <div>
            <span className="text-xs font-semibold uppercase tracking-wide text-indigo-500 dark:text-indigo-400">
              Machine configuration
            </span>
            <h4 className="text-lg font-semibold text-slate-900 dark:text-slate-100">
              Hardware and connection
            </h4>
            <p className="text-sm text-slate-500 dark:text-slate-400">
              {isLoading ? "Collecting measurements…" : metrics
                ? <MeasurementTime value={metrics.timestamp} /> : "Hardware measurements unavailable"}
            </p>
          </div>
        </div>

        <MeasurementGrid items={stats} loading={isLoading} failed={isError} hasData={!!metrics} />
        {metrics && <p className="text-xs leading-relaxed text-slate-600 dark:text-slate-300">
          {metrics.measured
            ? <>
                <span title="384 × 384 matrix multiplication including transfers. Median of seven runs after two warm-ups.">
                  FP32 matrix test
                </span> · <MeasurementTime value={metrics.calibratedAt} />
                <br />Network rates use completed transfers from the last 15 minutes.
              </>
            : "Update the Windows app to measure compute speed and network transfers."}
        </p>}
      </div>
    </div>
  );
};
