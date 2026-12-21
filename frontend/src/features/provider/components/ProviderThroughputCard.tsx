import { Message } from "../../../shared/components/Message";
import { useEffect, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Activity, BrainCircuit, Cpu, HardDrive, MemoryStick, Pause, Play, Wifi } from "lucide-react";
import { DesktopBridge, type HardwareMetrics, type SharingStatus } from "../../../shared/services/DesktopBridge";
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
  const [sharing, setSharing] = useState<SharingStatus | null>(null);
  const [changing, setChanging] = useState(false);
  const [sharingError, setSharingError] = useState("");

  useEffect(() => {
    if (!DesktopBridge.isAvailable() || changing) return;
    let active = true;
    let pending = false;
    const refresh = async () => {
      if (pending || !active || document.visibilityState !== "visible") return;
      pending = true;
      try {
        const status = await DesktopBridge.sharing();
        if (active) setSharing(status);
      } catch {
        if (active) setSharing(null);
      } finally {
        pending = false;
      }
    };
    void refresh();
    const timer = window.setInterval(refresh, 5000);
    document.addEventListener("visibilitychange", refresh);
    return () => {
      active = false;
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", refresh);
    };
  }, [changing]);

  const toggleSharing = async () => {
    if (!sharing?.signedIn || changing) return;
    setChanging(true);
    setSharingError("");
    try {
      setSharing(await DesktopBridge.sharing(!sharing.enabled));
    } catch {
      setSharingError("Could not change sharing. Check the Windows app.");
    } finally {
      setChanging(false);
    }
  };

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
                  : "Connecting to the network…"
                : sharing?.signedIn ? "Sharing is off on this PC."
                : sharing ? "Waiting for Windows to confirm your sign-in…" : "Manage sharing in the latest Windows app."}
            </p>
          </div>
          {sharing?.signedIn && (
            <button type="button" disabled={changing} onClick={toggleSharing}
              className="inline-flex shrink-0 items-center justify-center gap-2 whitespace-nowrap rounded-lg bg-white px-4 py-2 text-sm font-semibold text-indigo-700 shadow-sm hover:bg-indigo-50 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-white disabled:opacity-70">
              {sharing.enabled ? <Pause size={15} /> : <Play size={15} />}
              {changing ? "Please wait…" : sharing.enabled ? "Pause sharing" : "Share this PC"}
            </button>
          )}
        </div>
      </div>

      <div className="space-y-6 p-6">
        {sharingError && <Message variant="danger">{sharingError}</Message>}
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
