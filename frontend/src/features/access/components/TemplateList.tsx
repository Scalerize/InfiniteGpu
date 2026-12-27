import { host } from "../../../shared/host";
import { useState } from "react";
import { RowActions } from "../../../shared/components/RowActions";
import { Activity, KeyRound, Braces, CodeXml, Pause, Rocket } from "lucide-react";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { PageActions } from "../../../shared/components/PageActions";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { NewTaskRequestDialog } from "../../requestor/components/NewTaskRequestDialog";
import { hintStyle } from "../../requestor/components/request/formStyles";
import type { Template, TemplateDetails } from "../contracts";
import type { PublishChange } from "../api";
import { card, keyLabel, rowHeading, shortDate } from "../presentation";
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
    <div>
      <h2 className={rowHeading}>Request templates</h2>
      <p className={hintStyle}>Each call creates one task. Publish a version with a single API key to start accepting requests.</p>
    </div>
    <ListPanel busy={templates.isLoading}>
      {templates.isLoading && <LoadingText className={card}>Loading templates…</LoadingText>}
      {templates.isError && !templates.data && <Message variant="danger">Unable to load templates.</Message>}
      {templates.data?.length === 0 && <EmptyState icon={Braces} title="Reuse a model from your code"
        description={host.canCreate ? "Choose an ONNX file or a Hugging Face model, define its inputs and set a cost limit. Drafts are free." : "Create a template on your computer to manage it here."} />}
      {templates.data?.map(item => {
        const key = item.keyId ? map.get(item.keyId) : undefined;
        const live = item.state === "Published";
        const pending = item.publishedVersion && item.publishedVersion < item.latestVersion;
        const change = (action: PublishChange["action"]) => open({ type: "change", item, action });
        const view = () => open({ type: "view", item });
        const runs = { label: "Runs", icon: Activity, to: "?tab=activity&template=" + item.id };
        const publish = { label: "Publish v" + item.latestVersion, icon: Rocket, run: () => change("publish") };
        return <article className={card + " @container"} key={item.id}>
          <div className="flex flex-col gap-4 @[35rem]:flex-row @[35rem]:items-center">
            <div className="min-w-0 flex-1 space-y-1">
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
            <RowActions
              name={item.name}
              visible={[
                { label: "Details", icon: CodeXml, run: view },
                live && !pending ? runs : publish,
              ]}
              more={[
                live && !pending ? { label: "Change key", icon: KeyRound, run: () => change("publish") } : runs,
                ...(live ? [{ label: "Pause", icon: Pause, run: () => change("pause") }] : []),
              ]}
              onArchive={() => change("archive")}
            />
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
