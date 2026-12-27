import { host } from "../../../../shared/host";
import { DeviceIcon, deviceDescription } from "../../../provider/components/DeviceIcon";
import { useId } from "react";
import { Globe2, Network, Monitor, MonitorOff, RefreshCw } from "lucide-react";
import { EmptyState } from "../../../../shared/components/EmptyState";
import { LoadingText } from "../../../../shared/components/LoadingText";
import { Message } from "../../../../shared/components/Message";
import { StatusLabel } from "../../../../shared/components/StatusLabel";
import { deviceName, useProviderDevices } from "../../../provider/queries/useProviderDevices";
import type { RunTarget } from "../../runTarget";
import { hintStyle, labelStyle, textButton } from "./formStyles";

const destinations = [
  { id: "network", title: "InfiniteGPU network", cost: "Pay per request", icon: Globe2,
    description: "Use other providers’ devices. Review the cost before you start." },
  { id: "mixed", title: "Mixed", cost: "Pay only for network use", icon: Network,
    description: "Split work between your devices and the InfiniteGPU network." },
  { id: "personal", title: "My PCs", cost: "No compute charge", icon: Monitor,
    description: "Use devices on your account. Sharing can stay off." },
] as const;

export function RunTargetStep({ target, onChange }: { target: RunTarget; onChange: (value: RunTarget) => void }) {
  const name = useId();
  const choices = host.mobile ? destinations.map(d => d.id === "personal" ? { ...d, title: "My devices" } : d) : destinations;
  return <div className="@container space-y-5">
    <fieldset className="grid min-w-0 gap-3 @2xl:grid-cols-3">
      <legend className="sr-only">Run on</legend>
      {choices.map(({ id, title, cost, icon: Icon, description }) =>
        <label key={id} className="flex min-w-0 cursor-pointer items-start gap-2 rounded-xl border border-slate-200 p-3.5 hover:border-indigo-300 has-checked:border-indigo-500 has-checked:bg-indigo-50/60 has-focus-visible:outline-2 has-focus-visible:outline-offset-2 has-focus-visible:outline-indigo-500 dark:border-slate-700 dark:hover:border-indigo-500 dark:has-checked:border-indigo-400 dark:has-checked:bg-indigo-950/60">
          <Icon aria-hidden size={20} className="mt-0.5 shrink-0 text-indigo-600 dark:text-indigo-400" />
          <span className="min-w-0 flex-1">
            <span className={labelStyle}>{title}</span>
            <span className="mt-0.5 block text-xs font-medium text-indigo-700 dark:text-indigo-300">{cost}</span>
            <span className={`mt-2 block ${hintStyle}`}>{description}</span>
          </span>
          <input type="radio" name={name} value={id} checked={id === target} aria-label={title}
            onChange={() => onChange(id)} className="mt-0.5 size-4 shrink-0 accent-indigo-600" />
        </label>)}
    </fieldset>
    {target !== "network" ? <ConnectedPCs mixed={target === "mixed"} /> :
      <p className={hintStyle}>Sharing lets your device earn money by running other people’s requests. You can send a paid request with Sharing off.</p>}
  </div>;
}

function ConnectedPCs({ mixed }: { mixed: boolean }) {
  const { devices } = useProviderDevices();
  const online = devices.data?.filter(pc => pc.connected || pc.personalOnly) ?? [];
  return <section className="space-y-2" aria-label="Connected devices">
    <div className="flex items-center justify-between gap-2">
      <h3 className={labelStyle}>Connected devices{devices.data && ` · ${online.length}`}</h3>
      <button type="button" className={textButton} onClick={() => void devices.refetch()} disabled={devices.isFetching}>
        <RefreshCw size={14} aria-hidden /> Refresh
      </button>
    </div>
    {devices.isError && <Message variant="warning" compact>Couldn’t refresh your devices. Check your connection and try again.</Message>}
    {devices.isPending ? <LoadingText>Checking your devices…</LoadingText> :
      online.length > 0 ? <ul className="divide-y divide-slate-200 rounded-xl border border-slate-200 dark:divide-slate-700 dark:border-slate-700">
        {online.map(pc => <li key={pc.id} className="flex min-w-0 items-center gap-2.5 px-3 py-2.5 text-sm">
          <DeviceIcon platform={pc} size={16} />
          <span className="min-w-0 flex-1 truncate font-medium text-slate-800 dark:text-slate-100" title={deviceName(pc)}>
            {deviceName(pc)}<span className="sr-only"> · {deviceDescription(pc)}</span>
          </span>
          {pc.isCurrent && <span className={hintStyle}>{host.currentDevice}</span>}
          <StatusLabel tone={pc.busy ? "active" : "online"}>{pc.busy ? "Busy" : "Ready"}</StatusLabel>
        </li>)}
      </ul> :
      !devices.isError && <EmptyState compact icon={MonitorOff} title="No devices connected"
        description={mixed ? "Sign in on a device and refresh to include it in this request." :
          "Open InfiniteGPU on a device, sign in with this account and refresh the list."} />}
    <p className={hintStyle} aria-live="polite">{mixed
      ? "Your devices run for free, even with Sharing off. If none are available or compatible, the network can run the whole request."
      : "InfiniteGPU transfers the files. Your request waits for a compatible device and never switches to the paid network."}</p>
  </section>;
}
