import { useId, type ReactNode } from "react";
import { ChevronRight } from "lucide-react";
import { hintStyle, inputStyle, labelStyle } from "./formStyles";

interface FieldProps {
  label: string;
  hint?: string;
  value: string;
  onChange: (value: string) => void;
  placeholder?: string;
  disabled?: boolean;
  type?: "number" | "text";
  maxLength?: number;
  min?: number;
  max?: number;
  step?: number | "any";
}

export function Field({ label, hint, value, onChange, type = "number", ...props }: FieldProps) {
  const id = useId();
  return (
    <div className="min-w-0 space-y-1.5">
      <label htmlFor={id} className={labelStyle}>{label}</label>
      <input id={id} type={type}
        value={value}
        className={inputStyle}
        onChange={event => onChange(event.target.value)}
        autoComplete="off"
        spellCheck={false}
        aria-describedby={hint ? id + "-hint" : undefined}
        {...props}
      />
      {hint && <p className={hintStyle} id={id + "-hint"}>{hint}</p>}
    </div>
  );
}

interface AdvancedProps {
  children: ReactNode;
  expanded?: boolean;
  label?: string;
}

export function Advanced({ children, label = "Execution settings", expanded }: AdvancedProps) {
  return (
    <details className="group/settings" open={expanded}>
      <summary className="flex w-fit cursor-pointer list-none items-center gap-1 text-sm font-medium text-indigo-600 focus-visible:outline-2 focus-visible:outline-indigo-500 dark:text-indigo-400">
        <ChevronRight className="h-4 w-4 group-open/settings:rotate-90" aria-hidden />
        {label}
      </summary>
      <div className="mt-4 space-y-4">{children}</div>
    </details>
  );
}

interface FileFieldProps {
  label: string;
  file: File | null;
  accept?: string;
  onChange: (value: File | null) => void;
  optional?: boolean;
}

export function FileField({ label, file, accept, onChange, optional }: FileFieldProps) {
  const id = useId();
  return (
    <div className="min-w-0 space-y-1.5">
      <label htmlFor={id} className={labelStyle}>{label}</label>
      <div className="relative min-w-0 rounded-lg border border-dashed border-slate-300 bg-slate-50 px-3 py-2.5 text-sm text-slate-600 focus-within:ring-2 focus-within:ring-indigo-500 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-300">
        <span className="block truncate">{file?.name ?? "Choose a file or drop it here"}</span>
        <input id={id} type="file" accept={accept}
          className="absolute inset-0 w-full cursor-pointer opacity-0"
          onChange={event => {
            const selected = event.target.files?.[0];
            if (selected) onChange(selected);
            event.target.value = "";
          }} />
      </div>
      {file && optional && <button className="text-xs text-indigo-600 dark:text-indigo-400" type="button" onClick={() => onChange(null)}>
        Remove file
      </button>}
    </div>
  );
}
