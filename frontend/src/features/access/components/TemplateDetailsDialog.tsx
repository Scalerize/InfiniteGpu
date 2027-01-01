import { useState } from "react";
import { Braces, Copy, Pencil } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { API_BASE_URL } from "../../../shared/utils/apiClient";
import { hintStyle, labelStyle, primaryButton, secondaryButton, splitGrid, textButton } from "../../requestor/components/request/formStyles";
import type { Template, TemplateDetails } from "../contracts";
import { exampleInputs } from "../inputExamples";
import { canUse, keyLabel } from "../presentation";
import { useApiKeys, useTemplate } from "../queries";
import { SignatureFields } from "./SignatureFields";

function command(details: TemplateDetails) {
  const { template, definition, version } = details;
  const inputs = exampleInputs(definition);
  const body = JSON.stringify({ version, inputs, max_cost_usd: definition.target === "Personal" ? 0 : definition.maxCostUsd ?? 0.01 }, null, 2);
  const base = API_BASE_URL || "https://api.infinite-gpu.scalerize.fr";
  return [
    `curl --fail-with-body --request POST "${base}/v1/templates/${template.id}/runs" \\`,
    '  -H "Authorization: Bearer $INFINITEGPU_API_KEY" \\',
    '  -H "Idempotency-Key: $RUN_ID" \\',
    '  -H "Content-Type: application/json" \\',
    "  --data-binary @- <<'JSON'",
    body, "JSON",
  ].join("\n");
}

function Details({ data, onEdit, onPublish }: { data: TemplateDetails; onEdit: () => void; onPublish: () => void }) {
  const [copied, setCopied] = useState<"ready" | "copied" | "manual">("ready");
  const { definition: model, template, version } = data;
  const live = template.state === "Published" && template.publishedVersion === version;
  const keys = useApiKeys(live);
  const assigned = keys.data?.find(key => key.id === template.keyId);
  const available = live && template.keyId && (!assigned || canUse(assigned));
  const curl = command(data);
  const copy = async () => {
    try { await navigator.clipboard.writeText(curl); setCopied("copied"); }
    catch { setCopied("manual"); }
  };
  return <div className="space-y-5">
    <div className="space-y-1">
      <h3 className={`[overflow-wrap:anywhere] ${labelStyle}`}>{model.source === "onnx" ? "ONNX graph" : model.model} · v{version}</h3>
      <p className={hintStyle}>{model.pipeline ?? "Inference"}{model.revision && " · " + model.revision.slice(0, 12)} · Up to {model.maxItems} {model.maxItems === 1 ? "item" : "items"} per call
        {model.maxCostUsd != null && ` · $${model.maxCostUsd} maximum`}</p>
      <p className={hintStyle}>{model.target === "Personal" ? "My PCs · No compute charge" :
        model.target === "Mixed" ? "Mixed · Only network use is billed" : "InfiniteGPU network"}</p>
      <p className={hintStyle}>Template ID <code className="select-text [overflow-wrap:anywhere]">{template.id}</code></p>
    </div>
    {model.allowTools && <section className="space-y-1">
      <h3 className={labelStyle}>Tools allowed</h3>
      <p className={hintStyle}>Your client can send function definitions in <code>tools</code> and run the requested functions. Each inference has its own cost limit.</p>
    </section>}
    <div className={splitGrid}>
      <SignatureFields title="Inputs" fields={model.inputs} />
      <SignatureFields title="Outputs" fields={model.outputs} />
    </div>
    {!available && template.state !== "Archived" && <Message variant="info" announce={false}>
      You can copy the command now.{" "}
      <button type="button" className="font-semibold underline underline-offset-2" onClick={onPublish}>
        {live ? "Change key" : `Publish v${version}`}
      </button>{" "}before running it.
    </Message>}
    <section className="space-y-2">
      <div className="flex flex-wrap justify-between gap-2">
        <h3 className={labelStyle}>Example call</h3>
        <button type="button" className={textButton} onClick={copy} aria-live="polite">
          <Copy size={14} /> {copied === "copied" ? "Copied" : "Copy cURL"}
        </button>
      </div>
      <p className={`${hintStyle} [overflow-wrap:anywhere]`}>Set INFINITEGPU_API_KEY to the secret for {available
        ? <strong>{assigned ? keyLabel(assigned) : `key ID ${template.keyId}`}</strong> : "the key you select when publishing"}.
        {" "}Use a unique RUN_ID for each new call. Replace sample values and check the spending limit.</p>
      {model.inputs.some(f => !["text", "json"].includes(f.kind)) && <p className={`${hintStyle} [overflow-wrap:anywhere]`}>
        For each file you include, request an upload with POST /v1/templates/{template.id}/inputs. PUT the file,
        then set the input to <code>{'{"uploadId":"UPLOAD_ID"}'}</code>.
      </p>}
      <pre className="max-h-64 overflow-auto rounded-xl bg-slate-950 p-4 font-mono text-xs leading-5 text-slate-100 select-text">{curl}</pre>
      {copied === "manual" && <p className={hintStyle}>Select the command and copy it manually.</p>}
    </section>
    <div className="flex justify-end"><button type="button" className={`inline-flex items-center gap-2 ${primaryButton}`} onClick={onEdit}>
      <Pencil size={14}/> Edit as new version
    </button></div>
  </div>;
}

export function TemplateDetailsDialog({ item, onDismiss, onEdit, onPublish }: {
  item: Template; onDismiss: () => void; onEdit: (value: TemplateDetails) => void; onPublish: (value: TemplateDetails) => void;
}) {
  const [version, setVersion] = useState(item.publishedVersion ?? item.latestVersion);
  const query = useTemplate(item.id, version);
  return <DialogShell open managedFocus onDismiss={onDismiss} title={item.name} closeLabel="Close template details"
    badgeIcon={<Braces size={14}/>} badgeLabel="Request template" containerClassName="max-w-3xl">
    {item.latestVersion > 1 && <div className="flex flex-wrap items-center gap-3">
      <button className={secondaryButton} type="button" disabled={version <= 1} onClick={() => setVersion(version - 1)}>Previous version</button>
      <span className={hintStyle}>v{version} of {item.latestVersion}</span>
      <button className={secondaryButton} type="button" disabled={version >= item.latestVersion} onClick={() => setVersion(version + 1)}>Next version</button>
    </div>}
    {query.isLoading && <LoadingText>Reading signature…</LoadingText>}
    {query.isError && <Message variant="danger">Unable to read this version.</Message>}
    {query.data && <Details data={query.data} key={version} onEdit={() => onEdit(query.data!)}
      onPublish={() => onPublish(query.data!)} />}
  </DialogShell>;
}
