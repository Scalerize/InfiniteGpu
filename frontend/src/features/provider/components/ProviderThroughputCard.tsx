import { suspensionNotices } from "../../../shared/services/DesktopBridge";
import { host } from "../../../shared/host";
import { Link } from "react-router-dom";
import { useSharing } from "../queries/useSharing";
import { useProviderDevices } from "../queries/useProviderDevices";
import { MyDevices } from "./MyDevices";
import { SharingControls } from "./SharingControls";

// Decorative contour lines. These are deliberately independent of any usage measurements.
const contours = Array.from({ length: 28 }, (_, line) =>
  `M0 ${170 - line * 2} C170 ${205 - line * 7} 190 ${-94 + line * 10} 380 ${89 + line * 4}
   S590 ${210 - line * 9} 745 ${-35 + line * 6}`);

function SharingBackdrop() {
  return <svg aria-hidden className="pointer-events-none absolute inset-y-0 right-0 h-full w-[62%] opacity-40 mask-l-from-15% mask-l-to-95% @xl:opacity-80"
    viewBox="0 0 720 200" preserveAspectRatio="none" fill="none">
    {contours.map((path, i) => <path key={path} d={path} stroke="white" strokeWidth="1.15"
      opacity={0.2 + i * 0.012} vectorEffect="non-scaling-stroke" />)}
  </svg>;
}

export function ProviderThroughputCard() {
  const roster = useProviderDevices();
  const controls = useSharing();
  const sharing = controls.status;
  if (!controls.visible) return <MyDevices roster={roster} />;
  const { local, devices, identified } = roster;
  const count = local?.completedLast24Hours ?? (identified && devices.data && !local ? 0 : null);
  const completed = count !== null && Number.isSafeInteger(count) && count >= 0
    ? `${count.toLocaleString()} ${count === 1 ? "subtask" : "subtasks"} completed`
    : devices.isPending ? "Checking completed subtasks…" : "Subtask count unavailable";
  const status = sharing?.suspensionReason ? suspensionNotices[sharing.suspensionReason] : sharing?.enabled
    ? sharing.connected
      ? sharing.direct ? "Sharing · Direct connections allowed" : "Sharing · Connected"
      : sharing.capacity.ready ? "Connecting to the network…" : "Waiting for free memory or disk space…"
    : sharing?.signedIn ? "Sharing is off on " + host.currentDeviceInline + "." : controls.notice;

  return <>
    <section className="relative isolate overflow-hidden rounded-xl bg-linear-to-br from-indigo-900 via-indigo-700 to-indigo-500 p-4 text-white @md:p-6 dark:from-indigo-950 dark:via-indigo-800 dark:to-indigo-600"
      aria-label={host.currentDevice}>
      <SharingBackdrop />
      <div className="relative">
        <p role="status" className="flex items-center gap-2.5 text-sm font-medium">
          <span aria-hidden className={`ml-0.5 size-2 shrink-0 rounded-full ring-4 ring-white/10 ${sharing?.connected
            ? "bg-emerald-300" : sharing?.enabled ? "bg-amber-300" : "bg-indigo-200"}`} />
          {status}
        </p>
        <h3 className="mt-3 text-2xl font-semibold tracking-tight tabular-nums @xl:text-[1.7rem]">{completed}</h3>
        <p className="mt-1 text-sm text-indigo-100">On {host.currentDeviceInline} in the last 24 hours</p>
        <div className="mt-5 flex flex-wrap items-center gap-x-5 gap-y-2">
          <SharingControls sharing={controls} dashboard />
          <Link to="/tasks?device=this" className="rounded py-2 text-sm font-semibold hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-white">View tasks</Link>
        </div>
      </div>
    </section>
    <MyDevices roster={roster} sharing={sharing} />
  </>;
}
