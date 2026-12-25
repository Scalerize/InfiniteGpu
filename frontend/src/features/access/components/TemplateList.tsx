import { useState } from "react";
import { Link } from "react-router-dom";
import { Activity, Archive, Braces, CodeXml, Pause, Plus, Rocket } from "lucide-react";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { PageActions } from "../../../shared/components/PageActions";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { NewTaskRequestDialog } from "../../requestor/components/NewTaskRequestDialog";
import { hintStyle, primaryButton } from "../../requestor/components/request/formStyles";
import type { Template, TemplateDetails } from "../contracts";
import type { PublishChange } from "../api";
import { actions, card, keyLabel, iconAction, rowHeading, shortDate } from "../presentation";
import { useApiKeys, useTemplates } from "../queries";
import { TemplateDetailsDialog } from "./TemplateDetailsDialog";
import { TemplateStateDialog } from "./TemplateStateDialog";

type Operation = { type: "wizard"; editing?: TemplateDetails } | { type: "view"; item: Template } |
  { type: "change"; item: Template; action: PublishChange["action"]; version?: number };

export function TemplateList() {
  const templates = useTemplates();
  const keys = useApiKeys();
  const map = new Map(keys.data?.map(item => [item.id, item]));
  const [dialog, open] = useState<Operation>();
  const close = () => open(undefined);

  return <section aria-label="Request templates" className="space-y-4">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 className={rowHeading}>Request templates</h2>
        <p className={hintStyle}>Each call creates one task. Publish a version with a single API key to start accepting requests.</p>
      </div>
      <button className={`inline-flex items-center gap-2 ${primaryButton}`} onClick={() => open({ type: "wizard" })}>
        <Plus size={16}/> New template
      </button>
    </div>
    <ListPanel busy={templates.isLoading}>
      {templates.isLoading && <LoadingText className={card}>Loading templates…</LoadingText>}
      {templates.isError && !templates.data && <Message variant="danger">Unable to load templates.</Message>}
      {templates.data?.length === 0 && <EmptyState icon={Braces} title="Reuse a model from your code"
        description="Choose an ONNX file or a Hugging Face model, define its inputs and set a cost limit. Drafts are free." />}
      {templates.data?.map(item => {
        const key = item.keyId ? map.get(item.keyId) : undefined;
        const live = item.state === "Published";
        const pending = item.publishedVersion && item.publishedVersion < item.latestVersion;
        const change = (action: PublishChange["action"]) => open({ type: "change", item, action });
        const view = () => open({ type: "view", item });
        return <article className={card} key={item.id}>
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div className="min-w-0 space-y-1">
              <div className="flex flex-wrap items-center gap-2">
                <button className={`min-w-0 text-left hover:underline ${rowHeading}`} onClick={view}>{item.name}</button>
                <span className={`rounded-full px-2 py-0.5 text-xs font-medium ${live
                  ? "bg-emerald-50 text-emerald-800 dark:bg-emerald-950 dark:text-emerald-300"
                  : "bg-slate-100 text-slate-600 dark:bg-slate-800 dark:text-slate-300"}`}>{item.state} v{item.publishedVersion ?? item.latestVersion}</span>
                {!!pending && <span className={hintStyle}>Draft v{item.latestVersion}</span>}
              </div>
              <p className={`[overflow-wrap:anywhere] ${hintStyle}`}>{key ? keyLabel(key) :
                item.keyId ? "Key " + item.keyId.slice(0, 8) : "No key assigned"} · {item.runs} {item.runs === 1 ? "run" : "runs"}</p>
              <p className={hintStyle}>{item.legacyTaskId ? "Imported from ONNX · " : ""}Updated {shortDate(item.updatedAtUtc)}</p>
            </div>
            <div className={actions}>
              <button className={iconAction} onClick={view}><CodeXml size={15}/> Details</button>
              <Link to={`?tab=activity&template=${item.id}`} className={iconAction}><Activity size={14}/> Runs</Link>
              <button className={iconAction} onClick={() => change("publish")}><Rocket size={14}/>
                {live && !pending ? "Change key" : `Publish v${item.latestVersion}`}</button>
              {live && <button className={iconAction} onClick={() => change("pause")}><Pause size={14}/> Pause</button>}
              <button className={iconAction} onClick={() => change("archive")}><Archive size={14}/> Archive</button>
            </div>
          </div>
        </article>;
      })}
      <PageActions query={templates} label="templates"/>
    </ListPanel>
    {dialog?.type === "wizard" && <NewTaskRequestDialog open template editing={dialog.editing} onDismiss={close} />}
    {dialog?.type === "view" && <TemplateDetailsDialog item={dialog.item} onDismiss={close}
      onPublish={({ template, version }) => open({ type: "change", item: template, action: "publish", version })}
      onEdit={editing => open({ type: "wizard", editing })} />}
    {dialog?.type === "change" && <TemplateStateDialog item={dialog.item} action={dialog.action}
      initialVersion={dialog.version} onDismiss={close} />}
  </section>;
}
