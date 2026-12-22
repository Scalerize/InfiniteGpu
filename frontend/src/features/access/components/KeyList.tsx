import { useState } from "react";
import { Link } from "react-router-dom";
import { Activity, KeyRound, Plus, RefreshCw, ShieldOff } from "lucide-react";
import { PageActions } from "../../../shared/components/PageActions";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { hintStyle, primaryButton, textButton } from "../../requestor/components/request/formStyles";
import type { KeyInfo } from "../contracts";
import { useApiKeys } from "../queries";
import { actions, canUse, card, keyState, iconAction, money, panel, rowHeading, shortDate } from "../presentation";
import { KeyDialog, RevokeDialog } from "./KeyDialog";

type Operation = { type: "create"; previous?: KeyInfo } | { type: "revoke"; item: KeyInfo; replacement?: KeyInfo };

export function KeyList() {
  const keys = useApiKeys();
  const [dialog, open] = useState<Operation>();
  const byId = new Map(keys.data?.map(item => [item.id, item]));
  return <section aria-label="API keys" className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 className={rowHeading}>API keys</h2>
        <p className={hintStyle}>Monthly usage includes pending reservations. Limits reset on the first day of each month, in UTC.</p>
      </div>
      <button className={`inline-flex items-center gap-2 ${primaryButton}`} onClick={() => open({ type: "create" })}>
        <Plus size={16}/> Create API key
      </button>
    </div>
    <div className={panel}>
      {keys.isLoading && <LoadingText className={card}>Loading keys…</LoadingText>}
      {keys.isError && !keys.data && <Message variant="danger">Unable to load API keys.</Message>}
      {keys.data?.length === 0 && <div className="flex flex-col items-center gap-3 px-5 py-14 text-center">
        <KeyRound size={25} className="text-indigo-500" />
        <h3 className={rowHeading}>Connect your first integration</h3>
        <p className={`max-w-sm ${hintStyle}`}>A key can run one or more published templates. Give it direct access to call models without a template.</p>
      </div>}
      {keys.data?.map(item => {
        const previous = item.rotatedFromId && byId.get(item.rotatedFromId);
        const active = canUse(item);
        return <article className={card} key={item.id}>
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div className="min-w-0 space-y-1">
              <div className="flex flex-wrap items-center gap-2">
                <h3 className={rowHeading}>{item.name || "Existing key"}</h3>
                <span className={`rounded-full px-2 py-0.5 text-xs font-medium ${active
                  ? "bg-emerald-50 text-emerald-800 dark:bg-emerald-950 dark:text-emerald-300"
                  : "bg-slate-100 text-slate-600 dark:bg-slate-800 dark:text-slate-300"}`}>{keyState(item)}</span>
                {item.synthetic && <span className="rounded-full bg-amber-50 px-2 py-0.5 text-xs text-amber-800 dark:bg-amber-950 dark:text-amber-200">Synthetic</span>}
              </div>
              <p className={hintStyle}><code>{item.prefix || item.id.slice(0, 8)}…</code> · {item.templatesOnly ? "Assigned templates" : "Templates and direct inference"} · Created {shortDate(item.createdAtUtc)}</p>
            </div>
            <div className={actions}>
              <Link to={`?tab=activity&key=${item.id}`} className={iconAction}><Activity size={14} /> Usage</Link>
              {active && <button className={iconAction} onClick={() => open({ type: "create", previous: item })}><RefreshCw size={14} /> Rotate</button>}
              {item.isActive && <button className={iconAction} onClick={() => open({ type: "revoke", item })}><ShieldOff size={14} /> Revoke</button>}
            </div>
          </div>
          <dl className="mt-4 grid grid-cols-2 gap-3 text-xs text-slate-700 md:grid-cols-4 dark:text-slate-200">
            <div><dt className={hintStyle}>This month</dt><dd className="tabular-nums [overflow-wrap:anywhere]">
              {money(item.usedUsd)}{item.monthlyLimitUsd && ` / ${money(item.monthlyLimitUsd)}`}</dd></div>
            <div><dt className={hintStyle}>Templates</dt><dd>{item.templates}</dd></div>
            <div><dt className={hintStyle}>Last used</dt><dd>{item.lastUsedAtUtc ? shortDate(item.lastUsedAtUtc) : "Never"}</dd></div>
            <div><dt className={hintStyle}>Expires</dt><dd>{item.expiresAtUtc ? shortDate(item.expiresAtUtc) : "No expiry"}</dd></div>
          </dl>
          {previous && previous.isActive && active && <div className="mt-3 flex flex-wrap items-center justify-between gap-2 rounded-lg bg-indigo-50 px-3 py-2 dark:bg-indigo-950">
            <p className={hintStyle}>Replaces <code>{previous.prefix}…</code> after you switch your integration.</p>
            <button type="button" className={textButton} onClick={() => open({ type: "revoke", item: previous, replacement: item })}>Finish rotation</button>
          </div>}
        </article>;
      })}
      <PageActions query={keys} label="keys" />
    </div>
    {dialog?.type === "create" && <KeyDialog previous={dialog.previous} onDismiss={() => open(undefined)} />}
    {dialog?.type === "revoke" && <RevokeDialog item={dialog.item} replacement={dialog.replacement} onDismiss={() => open(undefined)} />}
  </section>;
}
