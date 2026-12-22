import type { ModelField } from "../contracts";
import { fieldDescription } from "../presentation";
import { hintStyle, labelStyle } from "../../requestor/components/request/formStyles";

export function SignatureFields({ fields, title }: { fields: ModelField[]; title: string }) {
  return <section className="min-w-0 space-y-2">
    <h3 className={labelStyle}>{title}</h3>
    <ul className="divide-y divide-slate-100 rounded-lg border border-slate-200 dark:divide-slate-700 dark:border-slate-700">
      {fields.map(field => <li key={field.name} className="px-3 py-2 [overflow-wrap:anywhere]">
        <p className="flex flex-wrap items-baseline gap-2 text-sm text-slate-800 dark:text-slate-100">
          <code>{field.name}</code>
          {field.fixed != null ? <span className={hintStyle}>Fixed</span> : field.optional && <span className={hintStyle}>Optional</span>}
        </p>
        <p className={hintStyle}>{fieldDescription(field)}</p>
      </li>)}
    </ul>
  </section>;
}
