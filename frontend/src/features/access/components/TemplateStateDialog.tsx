import { useState } from "react";
import { Braces } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { Message } from "../../../shared/components/Message";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { hintStyle, inputStyle, labelStyle, primaryButton, secondaryButton } from "../../requestor/components/request/formStyles";
import type { Template } from "../contracts";
import type { PublishChange } from "../api";
import { canUse } from "../presentation";
import { useApiKeys, useChangeTemplate } from "../queries";
import { KeyPicker } from "./KeyPicker";

const changes = {
  publish: { title: "Publish template", help: "One active key can call this version. Publishing replaces the previous access settings." },
  pause: { title: "Pause template", help: "New requests will be blocked until you publish again. Running tasks can finish." },
  archive: { title: "Archive template", help: "This permanently removes the template from the active list and stops new requests. Your run history is preserved." },
};

export function TemplateStateDialog({ item, action, initialVersion, onDismiss }: {
  item: Template; action: PublishChange["action"]; initialVersion?: number; onDismiss: () => void;
}) {
  const [keyId, setKeyId] = useState(item.keyId ?? "");
  const [version, setVersion] = useState(String(initialVersion ?? item.latestVersion));
  const keys = useApiKeys(action === "publish");
  const change = useChangeTemplate();
  const config = changes[action];
  const publish = action === "publish";
  const valid = !publish || (keys.data?.some(key => key.id === keyId && canUse(key)) &&
    Number.isInteger(+version) && +version >= 1 && +version <= item.latestVersion);
  return <DialogShell open managedFocus onDismiss={onDismiss} dismissDisabled={change.isPending} closeLabel="Close template action"
    title={config.title} helperText={config.help} badgeIcon={<Braces size={14}/>} badgeLabel="API access" containerClassName="max-w-xl">
    <div className="space-y-4">
      <div className="rounded-lg bg-slate-50 p-4 dark:bg-slate-800">
        <h3 className={`[overflow-wrap:anywhere] ${labelStyle}`}>{item.name}</h3>
        <p className={hintStyle}>Latest version {item.latestVersion}{item.publishedVersion ? ` · Last published v${item.publishedVersion}` : ""}</p>
      </div>
      {publish && <>
        {item.latestVersion > 1 && <label className={labelStyle}>Version to publish
          <input className={`mt-1 ${inputStyle}`} type="number" min={1} max={item.latestVersion} step={1} value={version}
            onChange={event => setVersion(event.target.value)} />
        </label>}
        <KeyPicker value={keyId} onChange={setKeyId} />
        {item.keyId && item.keyId !== keyId && <p className={hintStyle}>Calls using the previous key will stop working.</p>}
      </>}
      {change.isError && <Message variant="danger">{displayMessage(change.error, "Couldn’t update the template. Refresh and retry.")}</Message>}
    </div>
    <div className="flex flex-wrap justify-end gap-3">
      <button type="button" disabled={change.isPending} className={secondaryButton} onClick={onDismiss}>Cancel</button>
      <button type="button" disabled={!valid || change.isPending}
        className={action === "archive" ? "rounded-lg bg-rose-700 px-4 py-2 text-sm font-semibold text-white" : primaryButton}
        onClick={() => change.mutate({ action, template: item, ...(publish ? { version: +version, keyId } : {}) },
          { onSuccess: onDismiss })}>{publish ? `Publish v${version}` : config.title}</button>
    </div>
  </DialogShell>;
}
