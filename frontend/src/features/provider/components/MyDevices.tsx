import { host } from "../../../shared/host";
import { DeviceIcon } from "./DeviceIcon";
import { useState } from "react";
import { Link } from "react-router-dom";
import { useHardwareMetrics } from "../queries/useHardwareMetrics";
import { Activity, ArrowRight, BrainCircuit, Cpu, HardDrive, MemoryStick, Wifi } from "lucide-react";
import type { HardwareMetrics, SharingStatus } from "../../../shared/services/DesktopBridge";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { MeasurementGrid } from "../../../shared/components/MeasurementGrid";
import { MeasurementTime } from "../../../shared/components/MeasurementTime";
import { Message } from "../../../shared/components/Message";
import { formatUtcToLocal } from "../../../shared/utils/dateTime";
import { deviceDescription, deviceName, type useProviderDevices } from "../queries/useProviderDevices";
import type { ProviderDevice } from "../types";
import { detailLink, ProviderRow, ProviderStatus, rowHeading } from "./ProviderRow";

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

const columns = "grid-cols-[minmax(0,1fr)_auto_1rem] @2xl:grid-cols-[1.25fr_1.35fr_1fr_0.85fr_1rem]";

function deviceState(pc?: ProviderDevice, sharing?: SharingStatus) {
  const connected = sharing ? sharing.connected : pc?.connected;
  if (connected && pc?.busy) return <ProviderStatus tone="active">Busy</ProviderStatus>;
  if (connected) return <ProviderStatus tone="online">{(!sharing && pc?.personalOnly) ? "Personal" : "Sharing"}</ProviderStatus>;
  if (sharing?.suspensionReason) return <ProviderStatus tone="muted">Paused</ProviderStatus>;
  if (sharing?.enabled) return <ProviderStatus tone="active">{sharing.capacity.ready ? "Connecting" : "Waiting"}</ProviderStatus>;
  return <ProviderStatus tone="muted">{sharing ? "Sharing off" : pc ? "Offline" : "Unavailable"}</ProviderStatus>;
}

function DeviceDetails({ pc, current, metrics, loading, failed }: {
  pc?: ProviderDevice;
  current: boolean;
  metrics?: HardwareMetrics;
  loading: boolean;
  failed: boolean;
}) {
  const hasMeasurements = metrics && Object.entries(metrics).some(([field, value]) =>
    field !== "timestamp" && field !== "calibratedAt" && field !== "measured" && value != null);
  return <>
    <div className="flex flex-wrap items-baseline justify-between gap-2 text-xs text-slate-600 dark:text-slate-300">
      <span>{loading ? "Collecting measurements…" : metrics?.timestamp
        ? <>{current ? "Measured" : "Last reported"} <MeasurementTime value={metrics.timestamp} /></>
        : hasMeasurements ? "Measurement time unavailable" : null}</span>
      {!current && pc?.lastSeenAtUtc && <span>Last seen {formatUtcToLocal(pc.lastSeenAtUtc)}</span>}
    </div>
    {failed || loading || hasMeasurements
      ? <MeasurementGrid items={measuredDevice(metrics, loading)} loading={loading} failed={failed} hasData={!!hasMeasurements} />
      : <EmptyState compact icon={Cpu} title="No hardware measurements yet"
        description={current ? "Measurements will appear when the app reports them."
          : "This device hasn’t reported its hardware yet. Check again after it connects."} />}
    {hasMeasurements && <p className="text-xs leading-relaxed text-slate-600 dark:text-slate-300">
      {metrics.measured && metrics.calibratedAt &&
        (metrics.cpuGflops != null || metrics.gpuGflops != null || metrics.npuGflops != null)
        ? <>
            <span title="384 × 384 matrix multiplication including transfers. Median of seven runs after two warm-ups.">
              FP32 matrix test
            </span> · <MeasurementTime value={metrics.calibratedAt} />
            {(metrics.networkDownlinkMbps != null || metrics.networkUplinkMbps != null) &&
              <><br />Network rates use completed transfers from the last 15 minutes.</>}
          </>
        : (pc ?? host).deviceKind === "phone" || metrics.measured ? null
        : "Update the Windows app to measure compute speed and network transfers."}
    </p>}
    <Link to={current ? "/tasks?device=this" : `/tasks?device=${pc?.id}`} className={detailLink}>
      <span className="min-w-0 [overflow-wrap:anywhere]">View tasks on {current ? host.currentDeviceInline : deviceName(pc)}</span>
      <ArrowRight size={15} className="shrink-0" aria-hidden />
    </Link>
  </>;
}

export function MyDevices({ roster, sharing }: {
  roster: ReturnType<typeof useProviderDevices>;
  sharing?: SharingStatus;
}) {
  const { local, devices, identified } = roster;
  const [expanded, setExpanded] = useState<string>();
  const hardware = useHardwareMetrics();
  const others = devices.data?.filter(pc => !pc.isCurrent) ?? [];

  function row(current: boolean, pc?: ProviderDevice) {
    const platform = pc ?? host;
    const key = current ? "this" : pc!.id;
    const metrics = current ? hardware.data : pc?.measurements;
    const graphics = metrics?.gpuName ?? metrics?.gpuVendor ?? "—";
    const free = metrics?.videoMemoryAvailable;
    const budget = metrics?.videoMemoryBudgetGb;
    const vram = free != null && (current || pc?.connected)
      ? `${physicalQuantity.format(free)}${budget != null ? " / " + physicalQuantity.format(budget) : ""} GiB` : "—";

    return <ProviderRow key={key} columns={columns} open={expanded === key}
      onToggle={() => setExpanded(expanded === key ? undefined : key)}
      summary={<>
        <span className="flex min-w-0 items-center gap-2.5">
          <span className="grid size-6 shrink-0 place-items-center rounded-lg bg-indigo-50 text-indigo-600 @[340px]:size-9 dark:bg-indigo-950 dark:text-indigo-300">
            <DeviceIcon platform={platform} />
          </span>
          <span className="min-w-0">
            <span className="block truncate font-semibold" title={deviceName(pc)}>{deviceName(pc)}</span>
            <span className="block text-xs text-slate-600 dark:text-slate-400">
              {current && pc && <>{host.currentDevice} · </>}{deviceDescription(platform, current)}
            </span>
            <span className="mt-0.5 block truncate text-xs text-slate-600 @2xl:hidden dark:text-slate-400" title={graphics}>{graphics}</span>
          </span>
        </span>
        <span className="hidden min-w-0 truncate @2xl:block" title={graphics}>{graphics}</span>
        <span className="hidden tabular-nums @2xl:block">{vram}</span>
        {current && host.mobile && !sharing ? <span aria-hidden /> : deviceState(pc, current ? sharing : undefined)}
      </>}>
      <DeviceDetails pc={pc} metrics={metrics} current={current}
        loading={current && hardware.isLoading} failed={current && hardware.isError} />
    </ProviderRow>;
  }

  return <section aria-labelledby="devices-heading" className="space-y-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 id="devices-heading" className="text-lg font-semibold">My devices</h3>
      {others.length > 0 && <Link to="/tasks" className={detailLink}>View all tasks <ArrowRight size={15} aria-hidden /></Link>}
    </div>
    {devices.isError && <Message variant="warning" compact>
      {devices.data ? "Couldn’t refresh your devices. Showing the last available data." : "Couldn’t load your other devices."}
      {" "}<button type="button" className="font-semibold underline" onClick={() => void devices.refetch()}>Retry</button>
    </Message>}
    {!devices.isPending && !identified && <Message variant="warning" compact>
      Couldn’t identify {host.currentDeviceInline}. It may also appear in your account list.
    </Message>}
    <ListPanel busy={devices.isPending}>
      <div aria-hidden className={`${rowHeading} ${columns}`}>
        <span>Device</span><span>Graphics</span><span>Free VRAM</span><span>Status</span>
      </div>
      {row(true, local)}
      {others.map(pc => row(false, pc))}
    </ListPanel>
  </section>;
}
