import type { ComponentProps, FormEventHandler, ReactNode } from "react";
import { Message } from "../../../shared/components/Message";

interface AuthFormProps {
  error: string | null;
  busy: boolean;
  submit: string;
  submitting: string;
  children: ReactNode;
  onSubmit: FormEventHandler<HTMLFormElement>;
  onEdit: () => void;
}

export function AuthForm({ error, busy, submit, submitting, children, onSubmit, onEdit }: AuthFormProps) {
  return (
    <form className="space-y-6" onSubmit={onSubmit} onChange={error ? onEdit : undefined}
      aria-busy={busy} noValidate data-clarity-mask="true">
      <fieldset disabled={busy} className="min-w-0 space-y-5">
        {children}
      </fieldset>
      {error && <Message variant="danger">{error}</Message>}
      <button type="submit" disabled={busy}
        className="inline-flex w-full items-center justify-center rounded-xl bg-indigo-600 px-4 py-3 text-sm font-semibold text-white shadow-lg shadow-indigo-500/30 transition hover:bg-indigo-500 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-65 dark:shadow-indigo-950/50">
        {busy ? submitting : submit}
      </button>
    </form>
  );
}

interface AuthFieldProps {
  id: string;
  label: string;
  type: "email" | "text" | "password";
  value: string;
  onValue: (value: string) => void;
  autoComplete: ComponentProps<"input">["autoComplete"];
  action?: ReactNode;
  placeholder?: string;
}

export function AuthField({ id, label, type, value, onValue, autoComplete, action, placeholder }: AuthFieldProps) {
  const code = autoComplete === "one-time-code";
  return (
    <div className="space-y-2">
      <div className="flex flex-wrap items-baseline justify-between gap-x-2 gap-y-1 text-sm font-medium">
        <label className="text-slate-700 dark:text-slate-300" htmlFor={id}>{label}</label>
        {action}
      </div>
      <input id={id} type={type} value={value} onChange={event => onValue(event.target.value)} required
          autoComplete={autoComplete} inputMode={code ? "numeric" : undefined} autoFocus={code}
          placeholder={placeholder ?? (code ? undefined : type === "email" ? "you@example.com" : type === "password" ? "••••••••" : "johndoe")}
        className="w-full rounded-xl border border-slate-200 bg-white px-4 py-3 text-sm text-slate-900 outline-none transition focus:border-indigo-400 focus:ring-2 focus:ring-indigo-200 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-100 dark:focus:border-indigo-500 dark:focus:ring-indigo-900/60" />
    </div>
  );
}
