import { useState, type FormEvent } from "react";
import { Check, Copy, KeyRound, RefreshCw, ShieldCheck } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { Message } from "../../../shared/components/Message";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { hintStyle, inputStyle, labelStyle, primaryButton, secondaryButton, splitGrid } from "../../requestor/components/request/formStyles";
import type { IssuedKey, KeyInfo } from "../contracts";
import { useIssueKey, useRevokeKey } from "../queries";

interface KeyDialogProps {
  previous?: KeyInfo;
  onDismiss: (newId?: string) => void;
}

export function KeyDialog({ previous, onDismiss }: KeyDialogProps) {
  const [issued, setIssued] = useState<IssuedKey>();
  const issuing = useIssueKey(setIssued);
  const [name, setName] = useState("");
  const [templatesOnly, setRestricted] = useState(true);
  const [limit, setLimit] = useState("");
  const [expiry, setExpiry] = useState("");
  const [synthetic, setSynthetic] = useState(false);
  const [clipboard, setClipboard] = useState<"ready" | "copied" | "manual">("ready");
  const dismiss = () => {
    if (issuing.isPending) return;
    setIssued(undefined);
    issuing.reset();
    onDismiss(issued?.id);
  };
  const submit = (event: FormEvent) => {
    event.preventDefault();
    event.stopPropagation();
    if (issued || issuing.isPending) return;
    issuing.mutate(previous?.id ?? { name: name.trim(), templatesOnly, synthetic,
      monthlyLimitUsd: limit ? Number(limit) : undefined, expiresAtUtc: expiry ? new Date(expiry).toISOString() : undefined });
  };
  const copy = async () => {
    if (!issued) return;
    try {
      await navigator.clipboard.writeText(issued.secret);
      setClipboard("copied");
    } catch { setClipboard("manual"); }
  };
  return <DialogShell open managedFocus onDismiss={dismiss} dismissDisabled={issuing.isPending}
    badgeIcon={<KeyRound size={14} />} badgeLabel="API access" closeLabel="Close key dialog"
    title={issued ? "Save your API key" : previous ? "Rotate API key" : "Create API key"}
    containerClassName="max-w-xl"
    helperText={issued ? "This is the only time you can see the full key. Store it in a secrets manager." :
      previous ? "Create a replacement with the same permissions, spending limit and expiration date." :
      "Give each integration its own key to track usage and control spending."}>
    {issued ? <div data-clarity-mask="true" className="space-y-5">
      <label className={labelStyle}>API key
        <textarea readOnly autoComplete="off" autoCorrect="off" spellCheck={false} rows={3}
          className={`mt-2 resize-none font-mono ${inputStyle}`} data-private="true"
          onFocus={event => event.currentTarget.select()} value={issued.secret} />
      </label>
      {previous && <p className={hintStyle}>Your old key still works. Update your integration, then choose
        “Finish rotation” to switch its templates and revoke it.</p>}
      {clipboard === "manual" && <Message variant="danger">Select the key and copy it manually.</Message>}
      <div className="flex flex-wrap justify-end gap-3">
        <button type="button" className={secondaryButton} onClick={dismiss}>Done</button>
        <button type="button" className={`inline-flex items-center gap-2 ${primaryButton}`} onClick={copy} aria-live="polite">
          {clipboard === "copied" ? <><Check size={16}/> Copied</> : <><Copy size={16}/> Copy key</>}
        </button>
      </div>
    </div> : <form onSubmit={submit} className="space-y-5">
      {previous ? <div className="space-y-2 rounded-xl bg-slate-50 p-4 dark:bg-slate-800">
        <p className={labelStyle}>{previous.name} · <code>{previous.prefix}…</code></p>
        <p className={hintStyle}>The old key remains active until you finish rotation. Templates keep using it in the meantime.</p>
      </div> : <>
        <label className={labelStyle}>Key name
          <input required autoFocus autoComplete="off" maxLength={128} value={name} onChange={e => setName(e.target.value)}
            className={`mt-1.5 ${inputStyle}`} placeholder="Production · OCR service" />
        </label>
        <fieldset className="space-y-2">
          <legend className={labelStyle}>Permissions</legend>
          {[
            { limited: true, label: "Assigned templates", help: "Run only the templates you publish with this key." },
            { limited: false, label: "Templates and direct inference", help: "Also submit ONNX and Hugging Face jobs, including text completions." }
          ].map(({ limited, label, help }) => <label key={label} className="flex cursor-pointer items-start gap-3 rounded-xl border border-slate-200 p-3 has-checked:border-indigo-400 has-checked:bg-indigo-50/60 dark:border-slate-700 dark:has-checked:border-indigo-500 dark:has-checked:bg-indigo-950/60">
            <input type="radio" name="scope" checked={templatesOnly === limited} onChange={() => setRestricted(limited)}
              className="mt-1 shrink-0 accent-indigo-600" />
            <span className="space-y-0.5"><span className={labelStyle}>{label}</span><span className={hintStyle}>{help}</span></span>
          </label>)}
        </fieldset>
        <div className={splitGrid}>
          <label className={labelStyle}>Monthly limit (USD)
            <input className={`mt-1.5 ${inputStyle}`} inputMode="decimal" type="number" step="0.000001"
              min="0.000001" max="1000000" placeholder="No limit" value={limit} onChange={e => setLimit(e.target.value)} />
          </label>
          <label className={labelStyle}>Expires on (optional)
            <input className={`mt-1.5 ${inputStyle}`} type="datetime-local" value={expiry} onChange={e => setExpiry(e.target.value)} />
          </label>
        </div>
        <label className="flex cursor-pointer items-start gap-2">
          <input type="checkbox" className="mt-1 accent-indigo-600" checked={synthetic} onChange={e => setSynthetic(e.target.checked)} />
          <span><span className={labelStyle}>Label runs as synthetic</span>
            <span className={hintStyle}>Mark test runs in your history and receipts. Standard rates apply.</span>
          </span>
        </label>
      </>}
      {issuing.isError && <Message variant="danger">{displayMessage(issuing.error, "Couldn’t create the key. Check your limit and expiration date.")}</Message>}
      <div className="flex flex-wrap justify-end gap-3">
        <button type="button" className={secondaryButton} disabled={issuing.isPending} onClick={dismiss}>Cancel</button>
        <button type="submit" className={`inline-flex items-center gap-2 ${primaryButton}`} disabled={issuing.isPending || (!previous && !name.trim())}>
          {previous ? <RefreshCw size={16} /> : <KeyRound size={16} />}
          {issuing.isPending ? "Creating…" : previous ? "Create replacement" : "Create key"}
        </button>
      </div>
    </form>}
  </DialogShell>;
}

export function RevokeDialog({ item, replacement, onDismiss }: {
  item: KeyInfo; replacement?: KeyInfo; onDismiss: () => void;
}) {
  const revoke = useRevokeKey();
  return <DialogShell open managedFocus onDismiss={onDismiss} dismissDisabled={revoke.isPending} closeLabel="Cancel key change"
    badgeIcon={<ShieldCheck size={14} />} badgeLabel="API keys" containerClassName="max-w-lg"
    title={replacement ? "Finish key rotation?" : "Revoke this API key?"}>
    <p className="text-sm leading-6 text-slate-700 dark:text-slate-200">
      <strong>{item.name}</strong> (<code>{item.prefix}…</code>) will stop accepting requests immediately.
      {replacement ? <> All linked templates will switch to <code>{replacement.prefix}…</code>.</> :
        item.templates > 0 && <> Linked templates ({item.templates}) will lose their key. Published templates will be paused.</>}
    </p>
    {revoke.isError && <Message variant="danger">Couldn’t update the key. Refresh the list and try again.</Message>}
    <div className="flex flex-wrap justify-end gap-3">
      <button type="button" disabled={revoke.isPending} className={secondaryButton} onClick={onDismiss}>Cancel</button>
      <button type="button" disabled={revoke.isPending}
        className={replacement ? primaryButton : "rounded-lg bg-rose-700 px-4 py-2 text-sm font-semibold text-white hover:bg-rose-600 disabled:opacity-60"}
        onClick={() => revoke.mutate({ key: item.id, replacement: replacement?.id }, { onSuccess: onDismiss })}>
        {replacement ? "Switch and revoke" : "Revoke key"}
      </button>
    </div>
  </DialogShell>;
}
