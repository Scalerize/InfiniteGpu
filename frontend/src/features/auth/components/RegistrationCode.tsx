import { useEffect, useState, type FormEvent } from "react";
import { confirmRegistration, type RegisterRequest } from "../api";
import { useAccountSession } from "../useAccountSession";
import { AuthField, AuthForm } from "./AuthForm";
import { AuthLayout } from "./AuthLayout";

export interface PendingRegistration {
  account: RegisterRequest;
  challengeId: string;
  resendAt: number;
}

interface Props {
  pending: PendingRegistration;
  sending: boolean;
  onAuthenticated: (id: string) => void;
  onEdit: () => void;
  onResend: () => void;
  error: string | null;
  setError: (message: string | null) => void;
}

const link = "min-h-11 px-2 font-semibold text-indigo-600 hover:text-indigo-500 disabled:cursor-default disabled:text-slate-500 dark:text-indigo-400 dark:disabled:text-slate-400";

export function RegistrationCode({ pending, sending, onAuthenticated, onEdit, onResend, error, setError }: Props) {
  const [code, setCode] = useState("");
  const confirm = useAccountSession(confirmRegistration, setError, onAuthenticated);
  const busy = sending || confirm.isPending;
  const [now, setNow] = useState(Date.now);
  const remaining = Math.max(0, Math.ceil((pending.resendAt - now) / 1000));

  useEffect(() => {
    if (!remaining) return;
    const timer = window.setTimeout(() => setNow(Date.now()), 1000);
    return () => window.clearTimeout(timer);
  }, [remaining]);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    if (code.length !== 6) {
      setError("Enter the six-digit code.");
      return;
    }
    setError(null);
    confirm.mutate({ account: pending.account, challengeId: pending.challengeId, code });
  }

  return (
    <AuthLayout title="Check your email" subtitle="Enter the six-digit code we sent you."
      footerHint={
        <div className="flex flex-wrap items-center justify-center gap-x-3">
          <button type="button" className={link} disabled={busy} onClick={onEdit}>Edit details</button>
          <button type="button" className={link} disabled={busy || remaining > 0} onClick={onResend}>
            {sending ? "Sending…" : remaining ? `Resend in ${remaining}s` : "Resend code"}
          </button>
        </div>
      }>
      <AuthForm submit="Create account" submitting={sending ? "Sending code…" : "Creating account…"}
        busy={busy} error={error} onEdit={() => setError(null)} onSubmit={submit}>
        <AuthField id="verificationCode" type="text" label="Verification code" autoComplete="one-time-code"
          value={code} onValue={value => setCode(value.replace(/\D/g, "").slice(0, 6))} />
      </AuthForm>
    </AuthLayout>
  );
}
