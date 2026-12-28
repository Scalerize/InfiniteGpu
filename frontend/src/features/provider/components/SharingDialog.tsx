import { host } from "../../../shared/host";
import { useState } from "react";
import { Check, CircuitBoard, Cpu, HardDrive, MemoryStick, SlidersHorizontal, Wallet } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { useHardwareMetrics } from "../queries/useHardwareMetrics";
import { paymentMode } from "../api/financeApi";
import { Message } from "../../../shared/components/Message";
import type { SharingPreferences, SharingStatus } from "../../../shared/services/DesktopBridge";
import { hintStyle, inputStyle, primaryButton, secondaryButton } from "../../requestor/components/request/formStyles";

type Limits = Pick<SharingPreferences, "ramGiB" | "cacheGiB" | "threads">;

const presets = [
  { title: "Light", ramGiB: 2, diskPercent: 10, threads: 1 },
  { title: "Balanced", ramGiB: 4, diskPercent: 25, threads: 2 },
  { title: "More power", ramGiB: 8, diskPercent: 50, threads: 4 },
] as const;

const custom = { title: "Custom" } as const;
const profiles = [...presets, custom] as const;
type Profile = (typeof profiles)[number];

const fields = [
  { key: "ramGiB", title: "RAM", unit: "GiB", icon: MemoryStick },
  { key: "cacheGiB", title: "Disk cache", unit: "GiB", icon: HardDrive },
  { key: "threads", title: "CPU threads", unit: "", icon: Cpu },
] as const;

interface Props {
  status: SharingStatus;
  edit: boolean;
  onDismiss: () => void;
  onApply: (value: SharingPreferences) => void;
  saving: boolean;
  failed: boolean;
}

export function SharingDialog({ status, edit, onDismiss, onApply, saving, failed }: Props) {
  const { capacity } = status;
  const hardware = useHardwareMetrics(true);
  // The cache ceiling is already capped by the desktop. Compute the share
  // from free space on the cache drive, then apply that ceiling once.
  const free = hardware.data?.storageFreeGb ?? capacity.cacheGiB;
  const fit = (p: Limits | (typeof presets)[number]) => ({
    ramGiB: Math.min(Math.max(1, capacity.ramGiB), p.ramGiB),
    cacheGiB: Math.min(Math.max(1, capacity.cacheGiB), "diskPercent" in p
      ? Math.max(1, Math.floor(free * p.diskPercent / 100)) : p.cacheGiB),
    threads: Math.min(capacity.threads, p.threads),
  });
  const [selected, setSelected] = useState<Profile>();
  const [manual, setManual] = useState<Limits>();
  const [options, setOptions] = useState(() => ({
    accelerators: status.accelerators, direct: status.firstSetup === true || status.direct,
    minimumGrossHourly: status.minimumGrossHourly,
  }));
  const saved = fit(status);
  const initial = status.firstSetup ? presets[1]
    : presets.find(p => fields.every(({ key }) => fit(p)[key] === saved[key])) ?? custom;
  const active = selected ?? initial;
  // A preset follows available capacity. Keep custom edits separate so switching
  // profiles never discards them, even if an edit temporarily matches a preset.
  const limits = active.title === "Custom" ? manual ?? saved : fit(active);
  const values = { ...options, ...limits };
  const select = (profile: Profile) => {
    if (profile === custom && !manual) setManual(initial === custom ? saved : limits);
    setSelected(profile);
  };
  const valid = (active === custom || !hardware.isLoading)
    && fields.every(({ key }) => Number.isInteger(values[key]) && values[key] > 0 && values[key] <= capacity[key])
    && values.minimumGrossHourly >= 0 && values.minimumGrossHourly <= 1000;
  return <DialogShell open managedFocus onDismiss={onDismiss} dismissDisabled={saving}
    badgeIcon={<CircuitBoard size={15} />} badgeLabel="Resource sharing" closeLabel="Close sharing settings"
    title={edit ? "Sharing limits" : "Earn by sharing " + host.currentDeviceInline}
    helperText={edit ? `Choose limits for ${host.currentDeviceInline}. Changes are saved for your account.`
      : host.mobile ? "Choose how much to share with the InfiniteGPU network."
      : paymentMode === "test" ? "Earn test credits for each job your device completes. Choose how much to share and pause at any time."
      : "Earn money when this device completes jobs. Choose how much to share and pause at any time."}
    containerClassName="sm:!max-w-[35rem]" contentWrapperClassName="!space-y-5 !p-5 sm:!p-7">
    {!capacity.ready && <Message variant="info">Waiting for available memory and disk space. The app will check again automatically.</Message>}
    <fieldset disabled={saving || !capacity.ready} className="min-w-0 space-y-5">
      <legend className="sr-only">Resources to share on {host.currentDeviceInline}</legend>
      <div role="group" aria-label="Sharing profiles" className="grid grid-cols-2 gap-2 sm:grid-cols-4">
        {profiles.map(p => <button key={p.title} type="button" aria-pressed={p === active}
          onClick={() => select(p)}
          className="relative min-w-0 rounded-xl border border-slate-200 px-1 py-3 text-center text-xs text-slate-700 transition hover:border-indigo-400 focus-visible:outline-indigo-500 aria-pressed:border-indigo-500 aria-pressed:bg-indigo-50 aria-pressed:text-indigo-700 dark:border-slate-700 dark:text-slate-200 dark:aria-pressed:border-indigo-400 dark:aria-pressed:bg-indigo-950/60 dark:aria-pressed:text-indigo-300">
          {p === active && <Check size={13} className="absolute top-1.5 right-1.5" aria-hidden />}
          <span className="mb-1 block font-semibold sm:text-sm">{p.title}</span>
          <span className="block text-[11px] leading-4 opacity-85 sm:text-xs">{p.title === "Custom" ? "Set limits" : <>
            {fit(p).ramGiB} GiB RAM
            <span className="block">{fit(p).cacheGiB} GiB cache</span>
          </>}</span>
        </button>)}
      </div>
      {active === custom && <div className="grid grid-cols-3 gap-2 sm:gap-4">
        {fields.map(({ key, title, icon: Icon, unit }) => {
          const invalid = capacity[key] > 0 && (!Number.isInteger(values[key]) || values[key] < 1 || values[key] > capacity[key]);
          return <label key={key} className="min-w-0 text-xs font-medium text-slate-700 dark:text-slate-200">
            <span className="mb-2 flex items-center gap-1.5"><Icon size={15} className="hidden text-slate-400 sm:block" />{title}</span>
            <span className="relative block">
              <input aria-label={title} type="number" step={1} min={1} max={Math.max(1, capacity[key])} inputMode="numeric"
                value={Number.isNaN(values[key]) ? "" : values[key]} aria-invalid={invalid}
                onChange={e => setManual({ ...limits, [key]: e.currentTarget.valueAsNumber })}
                className={`${inputStyle} !px-2 aria-invalid:border-rose-500 ${unit ? "!pr-8" : ""}`} />
              {unit && <span className="pointer-events-none absolute inset-y-0 right-2 flex items-center text-[11px] font-normal text-slate-500 dark:text-slate-400">{unit}</span>}
            </span>
            <span className={`mt-1 block text-[11px] font-normal ${invalid ? "text-rose-600 dark:text-rose-400" : "text-slate-500 dark:text-slate-400"}`}>
              {capacity[key] ? `1–${capacity[key]} ${unit}` : "Unavailable"}
            </span>
          </label>;
        })}
      </div>}
      <div className="space-y-3">
        {([["accelerators", "Use my GPU or NPU for compatible jobs", "Accelerators are used only when available."],
           ["direct", "Allow direct connections", "Faster transfers may expose your IP address to other providers and the discovery service."]] as const)

          .map(([key, title, description]) => <label key={key} className="flex cursor-pointer items-start gap-3">
            <input type="checkbox" checked={values[key]} onChange={e => setOptions({ ...options, [key]: e.target.checked })}
              className="mt-0.5 size-4 shrink-0 rounded accent-indigo-600" />
            <span><span className="block text-sm font-medium text-slate-800 dark:text-slate-100">{title}</span>
              <span className={hintStyle}>{description}</span></span>
          </label>)}
      </div>
      {(edit || host.mobile) && <label className="block space-y-1">
        <span className="flex items-center gap-2 text-sm font-medium text-slate-700 dark:text-slate-200"><SlidersHorizontal size={15} />Minimum reference rate · USD per hour</span>
        <input type="number" min={0} max={1000} step="any" value={Number.isNaN(values.minimumGrossHourly) ? "" : values.minimumGrossHourly}
          onChange={e => setOptions({ ...options, minimumGrossHourly: e.currentTarget.valueAsNumber })} className={inputStyle} />
        <span className={hintStyle}>Zero accepts all offers. This filters offers by the rate for their workload. Earnings depend on useful work completed.</span>
      </label>}
      <div className="flex gap-2.5 rounded-xl bg-emerald-50 px-3 py-3 text-xs leading-relaxed text-emerald-900 dark:bg-emerald-950/50 dark:text-emerald-200">
        <Wallet size={16} className="mt-0.5 shrink-0" />
        <p>{!host.mobile && paymentMode === "test" ? "Test credits have no cash value." : "Earnings depend on the work available."}
          {" "}The disk cache grows as needed. Jobs use electricity and network data.</p>
      </div>
      <p className={hintStyle}>{host.mobile
        ? "Sharing runs in the background on unmetered Wi-Fi while charging. It pauses when you use your phone and resumes after a minute of inactivity."
        : "Sharing continues in the tray and resumes when you reopen InfiniteGPU. Pause in Settings to keep it off."}</p>
    </fieldset>
    {failed && <Message variant="danger">Could not save your limits. Check available resources or pause the current job before trying again.</Message>}
    <div className="flex flex-wrap justify-end gap-2 border-t border-slate-100 pt-4 dark:border-slate-800">
      <button type="button" className={secondaryButton} disabled={saving} onClick={onDismiss}>{edit ? "Cancel" : "Not now"}</button>
      <button type="button" className={primaryButton} disabled={saving || !valid || !capacity.ready}
        onClick={() => onApply(values)}>{saving ? "Saving…" : edit ? "Save changes" : "Start sharing"}</button>
    </div>
  </DialogShell>;
}
