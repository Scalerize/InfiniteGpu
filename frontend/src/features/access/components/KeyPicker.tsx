import { useState } from "react";
import { KeyRound } from "lucide-react";
import { SelectDropdown } from "../../../shared/components/SelectDropdown";
import { PageActions } from "../../../shared/components/PageActions";
import { hintStyle, labelStyle, textButton } from "../../requestor/components/request/formStyles";
import { canUse, keyLabel } from "../presentation";
import { useApiKeys } from "../queries";
import { KeyDialog } from "./KeyDialog";

export function KeyPicker({ value, onChange, optional }: {
  value?: string; onChange: (id: string) => void; optional?: boolean;
}) {
  const keys = useApiKeys();
  const [creating, setCreating] = useState(false);
  const items = (keys.data ?? []).filter(canUse);
  const options = items.map(key => ({ value: key.id, label: keyLabel(key) + (key.synthetic ? " · Synthetic" : "") }));
  if (optional) options.unshift({ value: "none", label: "Assign later" });
  return <div className="min-w-0 space-y-2">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <span className={labelStyle}>API key</span>
      <button className={textButton} type="button" onClick={() => setCreating(true)}><KeyRound size={14} /> Create key</button>
    </div>
    <SelectDropdown ariaLabel="API key" options={options} disabled={!options.length || keys.isLoading}
      value={value || (optional ? "none" : "")} onValueChange={id => onChange(id === "none" ? "" : id)}
      placeholder={keys.isLoading ? "Loading…" : items.length ? "Select an active key" : "Create a key to publish"}
      triggerClassName="[&>span]:truncate" contentClassName="max-w-[calc(100vw-2rem)] [overflow-wrap:anywhere]" />
    {value && !items.some(key => key.id === value) && !keys.isFetching &&
      <p className={hintStyle}>Load the assigned key or choose another active key.</p>}
    <PageActions query={keys} label="keys" />
    {creating && <KeyDialog onDismiss={id => { setCreating(false); if (id) onChange(id); }} />}
  </div>;
}
