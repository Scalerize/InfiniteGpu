import { useId, useState } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { chooseComponents, initialComponent, validComponentChoice, type ModelAlternatives } from "../../modelSelection";
import type { RequestDraft } from "../../requestDraft";
import { hintStyle, labelStyle, secondaryButton } from "./formStyles";
import { Field } from "./Fields";

export function ComponentChoices({ data, draft, onChange }: {
  data: ModelAlternatives; draft: RequestDraft; onChange: (draft: RequestDraft) => void;
}) {
  const id = useId();
  const fields = data.components ?? [];
  const [values, setValues] = useState<Record<string, string>>(() => Object.fromEntries(fields.map(item => [
    item.role, initialComponent(item, data.componentPins, draft.inference.componentPins),
  ])));
  const [custom, setCustom] = useState<string>();
  const ready = fields.every(item => validComponentChoice(item, values[item.role]?.trim()) &&
    (custom !== item.role || !!values[item.role]?.trim()));
  return <div className="space-y-3">
    {fields.map((item, index) => {
      const field = `${id}-${index}`;
      if (item.role === "adapter_basis" && data.componentPins?.[values[item.role]])
        return <p key={item.role} className={hintStyle}>
          Base model confirmed. Choose the components it needs to run.
        </p>;
      const choices = item.candidates.map(path => ({ value: path, label: path }));
      if (item.optional) choices.unshift({ value: "skip", label: "Skip this component" });
      if (item.allowCompatibleSource) choices.push({ value: "custom", label: "Another compatible model" });
      const editing = custom === item.role;
      return <div className="space-y-1.5" key={item.role}>
        <label className={labelStyle} htmlFor={field}>
          {item.role.replaceAll("_", " ")}{item.optional && " (optional)"}
        </label>
        {choices.length > 0 ? <SelectDropdown id={field} options={choices}
          value={editing ? "custom" : values[item.role] || (item.optional ? "skip" : "")} placeholder="Choose a source"
          onValueChange={choice => {
            if (item.allowCompatibleSource) setCustom(choice === "custom" ? item.role : undefined);
            setValues(old => ({ ...old, [item.role]: choice === "skip" || choice === "custom" ? "" : choice }));
          }} /> :
          <p className={hintStyle}>The author hasn’t provided a public source for this component.</p>}
        {editing && <Field type="text" label="Compatible model ID" placeholder="owner/model" maxLength={384}
          value={values[item.role] ?? ""} onChange={value => setValues(old => ({ ...old, [item.role]: value }))}
          hint={`Choose a public ${item.library} model you have permission to use. We’ll check that it fits.`} />}
      </div>;
    })}
    {ready && <button className={secondaryButton} type="button" onClick={() => onChange(chooseComponents(draft, data, values))}>
      Use these components
    </button>}
    <p className={hintStyle}>Next checks the selected sources and fixes their revisions for this run.</p>
  </div>;
}
