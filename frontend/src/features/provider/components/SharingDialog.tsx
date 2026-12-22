import { useState } from "react";
import { Check, CircuitBoard, Cpu, HardDrive, MemoryStick, SlidersHorizontal, Wallet } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { paymentMode } from "../api/financeApi";
import { Message } from "../../../shared/components/Message";
import type { SharingPreferences, SharingStatus } from "../../../shared/services/DesktopBridge";
import { hintStyle, inputStyle, primaryButton, secondaryButton } from "../../requestor/components/request/formStyles";

const profiles = [
  { title: "Light", ramGiB: 2, cacheGiB: 8, threads: 1 },
  { title: "Balanced", ramGiB: 4, cacheGiB: 32, threads: 2 },
  { title: "More power", ramGiB: 8, cacheGiB: 64, threads: 4 },
] as const;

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
  const fit = (p: Pick<SharingPreferences, "ramGiB" | "cacheGiB" | "threads">) => ({
    ramGiB: Math.min(Math.max(1, capacity.ramGiB), p.ramGiB),
    cacheGiB: Math.min(Math.max(1, capacity.cacheGiB), p.cacheGiB),
    threads: Math.min(capacity.threads, p.threads),
  });
  // Capacity can recover while this dialog is open. Preserve any manual choices.
  const [draft, setValues] = useState<SharingPreferences>();
  const values = draft ?? {
    ...fit(status), accelerators: status.accelerators, direct: status.direct, minimumGrossHourly: status.minimumGrossHourly,
  };
  const valid = fields.every(({ key }) => Number.isInteger(values[key]) && values[key] > 0 && values[key] <= capacity[key])
    && values.minimumGrossHourly >= 0 && values.minimumGrossHourly <= 1000;
  const index = profiles.findIndex(p => fields.every(({ key }) => fit(p)[key] === values[key]));
  return <DialogShell open managedFocus onDismiss={onDismiss} dismissDisabled={saving}
    badgeIcon={<CircuitBoard size={15} />} badgeLabel="Resource sharing" closeLabel="Close sharing settings"
    title={edit ? "Sharing limits" : "Earn by sharing this PC"}
    helperText={edit ? "Choose limits for this PC. Changes are saved for your account."
      : paymentMode === "test" ? "Earn test credits for each job your PC completes. Choose how much to share and pause at any time."
      : "Earn money when this PC completes jobs. Choose how much to share and pause at any time."}
    containerClassName="sm:!max-w-[35rem]" contentWrapperClassName="!space-y-5 !p-5 sm:!p-7">
    {!capacity.ready && <Message variant="info">Waiting for available memory and disk space. This PC will check again automatically.</Message>}
    <fieldset disabled={saving || !capacity.ready} className="min-w-0 space-y-5">
      <legend className="sr-only">Resources to share on this PC</legend>
      <div role="group" aria-label="Sharing profiles" className="grid grid-cols-3 gap-2">
        {profiles.map((p, i) => <button key={p.title} type="button" aria-pressed={i === index}
          onClick={() => setValues({ ...values, ...fit(p) })}
          className="relative min-w-0 rounded-xl border border-slate-200 px-1 py-3 text-center text-xs text-slate-700 transition hover:border-indigo-400 focus-visible:outline-indigo-500 aria-pressed:border-indigo-500 aria-pressed:bg-indigo-50 aria-pressed:text-indigo-700 dark:border-slate-700 dark:text-slate-200 dark:aria-pressed:border-indigo-400 dark:aria-pressed:bg-indigo-950/60 dark:aria-pressed:text-indigo-300">
          {i === index && <Check size={14} className="absolute top-2.5 right-2 hidden sm:block" />}
          <span className="mb-1 block font-semibold sm:text-sm">{p.title}</span>
          <span className="text-[11px] opacity-85 sm:text-xs">{fit(p).ramGiB} GiB RAM</span>
        </button>)}
      </div>
      <div className="grid grid-cols-3 gap-2 sm:gap-4">
        {fields.map(({ key, title, icon: Icon, unit }) => {
          const invalid = capacity[key] > 0 && (!Number.isInteger(values[key]) || values[key] < 1 || values[key] > capacity[key]);
          return <label key={key} className="min-w-0 text-xs font-medium text-slate-700 dark:text-slate-200">
            <span className="mb-2 flex items-center gap-1.5"><Icon size={15} className="hidden text-slate-400 sm:block" />{title}</span>
            <span className="relative block">
              <input aria-label={title} type="number" step={1} min={1} max={Math.max(1, capacity[key])} inputMode="numeric"
                value={Number.isNaN(values[key]) ? "" : values[key]} aria-invalid={invalid}
                onChange={e => setValues({ ...values, [key]: e.currentTarget.valueAsNumber })}
                className={`${inputStyle} !px-2 aria-invalid:border-rose-500 ${unit ? "!pr-8" : ""}`} />
              {unit && <span className="pointer-events-none absolute inset-y-0 right-2 flex items-center text-[11px] font-normal text-slate-500 dark:text-slate-400">{unit}</span>}
            </span>
            <span className={`mt-1 block text-[11px] font-normal ${invalid ? "text-rose-600" : "text-slate-500 dark:text-slate-400"}`}>
              {capacity[key] ? `1–${capacity[key]} ${unit}` : "Unavailable"}
            </span>
          </label>;
        })}
      </div>
      <div className="space-y-3">
        {([["accelerators", "Use my GPU or NPU for compatible jobs", "Accelerators are used only when available."],
           ["direct", "Allow direct connections", "Faster transfers may expose your IP address to other providers and the discovery service."]] as const)
          .map(([key, title, description]) => <label key={key} className="flex cursor-pointer items-start gap-3">
            <input type="checkbox" checked={values[key]} onChange={e => setValues({ ...values, [key]: e.target.checked })}
              className="mt-0.5 size-4 shrink-0 rounded accent-indigo-600" />
            <span><span className="block text-sm font-medium text-slate-800 dark:text-slate-100">{title}</span>
              <span className={hintStyle}>{description}</span></span>
          </label>)}
      </div>
      {edit && <label className="block space-y-1">
        <span className="flex items-center gap-2 text-sm font-medium text-slate-700 dark:text-slate-200"><SlidersHorizontal size={15} />Minimum reference rate · USD per hour</span>
        <input type="number" min={0} max={1000} step="any" value={Number.isNaN(values.minimumGrossHourly) ? "" : values.minimumGrossHourly}
          onChange={e => setValues({ ...values, minimumGrossHourly: e.currentTarget.valueAsNumber })} className={inputStyle} />
        <span className={hintStyle}>Zero accepts all offers. This filters offers by the rate for their workload. Earnings depend on useful work completed.</span>
      </label>}
      <div className="flex gap-2.5 rounded-xl bg-emerald-50 px-3 py-3 text-xs leading-relaxed text-emerald-900 dark:bg-emerald-950/50 dark:text-emerald-200">
        <Wallet size={16} className="mt-0.5 shrink-0" />
        <p>{paymentMode === "test" ? "Test credits have no cash value." : "Earnings depend on the work available."}
          {" "}The disk cache grows as needed. Jobs use electricity and network data.</p>
      </div>
      <p className={hintStyle}>Sharing continues in the tray and resumes when you reopen InfiniteGPU. Pause in Settings to keep it off.</p>
    </fieldset>
    {failed && <Message variant="danger">Could not save your limits. Check available resources or pause the current job before trying again.</Message>}
    <div className="flex flex-wrap justify-end gap-2 border-t border-slate-100 pt-4 dark:border-slate-800">
      <button type="button" className={secondaryButton} disabled={saving} onClick={onDismiss}>{edit ? "Cancel" : "Not now"}</button>
      <button type="button" className={primaryButton} disabled={saving || !valid || !capacity.ready}
        onClick={() => onApply(values)}>{saving ? "Saving…" : edit ? "Save changes" : "Start sharing"}</button>
    </div>
  </DialogShell>;
}
