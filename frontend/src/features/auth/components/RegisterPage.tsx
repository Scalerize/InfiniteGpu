import { useMutation } from "@tanstack/react-query";
import { host } from "../../../shared/host";
import { displayMessage } from "../../../shared/utils/displayMessage";
import { AuthField, AuthForm } from "./AuthForm";
import { type FormEvent, useEffect, useMemo, useRef, useState } from 'react';
import { Link, Navigate, useLocation, useNavigate } from 'react-router-dom';
import { allowFirstSharing, recordLaunch, validCode } from '../acquisition';
import { requestCode, type RegisterRequest } from '../api';
import { RegistrationCode, type PendingRegistration } from './RegistrationCode';
import { AuthLayout } from './AuthLayout';
import { useAuthStore } from '../stores/authStore';

interface RegisterFormState extends RegisterRequest {
  confirmPassword: string;
}

const DEFAULT_FORM: RegisterFormState = {
  userName: '',
  email: '',
  password: '',
  confirmPassword: '',
  subscribeToNewsletter: true
};

export const RegisterPage = () => {
  const [form, setForm] = useState<RegisterFormState>(DEFAULT_FORM);
  const [error, setError] = useState<string | null>(null);

  const user = useAuthStore(state => state.user);
  const { pathname, hash } = useLocation();
  const navigate = useNavigate();
  const [linked, setLinked] = useState<string>();
  const reported = useRef<string | undefined>(undefined);
  const [pending, setPending] = useState<PendingRegistration>();
  const mutation = useMutation({
    mutationFn: requestCode,
    retry: false,
    gcTime: 0,
    onSuccess(ticket, account) {
      setError(null);
      setPending({ account, challengeId: ticket.challengeId, resendAt: Date.now() + ticket.resendSeconds * 1000 });
    },
    onError(reason) {
      setError(displayMessage(reason, "Couldn’t send the code. Try again later."));
    },
  });

  useEffect(() => {
    if (!hash || user) return;
    // A second activation can update just the fragment in the current WebView.
    const code = validCode(hash.slice(1));
    void navigate(pathname, { replace: true });
    if (code && reported.current !== code) {
      reported.current = code;
      setLinked(code);
      recordLaunch(code);
    }
  }, [hash, pathname, navigate, user]);

  const submitHandler = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    setError(null);

    if (!form.userName.trim()) {
      setError('A username is required.');
      return;
    }

    if (!form.email.trim()) {
      setError('An email address is required.');
      return;
    }

    if (!form.password || !form.confirmPassword) {
      setError('Both password fields are required.');
      return;
    }

    if (form.password !== form.confirmPassword) {
      setError('Passwords do not match.');
      return;
    }

    if (mutation.isPending) return;
    const acquisitionCode = linked;
    mutation.mutate({
      ...(acquisitionCode && { acquisitionCode }),
      userName: form.userName.trim(),
      email: form.email.trim().toLowerCase(),
      password: form.password,
      subscribeToNewsletter: form.subscribeToNewsletter
    });
  };

  const footerHint = useMemo(
    () => (
      <>
        Already have access?{' '}
        <Link to="/auth/login" className="font-semibold text-indigo-600 hover:text-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300">
          Sign in here
        </Link>
      </>
    ),
    []
  );

  if (user) {
    return <Navigate to="/" replace />;
  }

  if (pending) {
    return <RegistrationCode key={pending.challengeId} pending={pending}
      onAuthenticated={id => { if (pending.account.acquisitionCode) allowFirstSharing(id); }}
      onEdit={() => { setError(null); setPending(undefined); mutation.reset(); }}
      onResend={() => { setError(null); mutation.mutate(pending.account); }}
      sending={mutation.isPending} error={error} setError={setError} />;
  }

  return (
    <AuthLayout
      title="Create your account"
      subtitle={host.mobile ? "Use one account for Studio and your tasks." : "Use one account to run models and earn from your device."}
      footerHint={footerHint}
    >
      <AuthForm submit="Create account" submitting="Sending code…" busy={mutation.isPending}
        error={error} onEdit={() => setError(null)} onSubmit={submitHandler}>
        <AuthField id="userName" type="text" label="Username" autoComplete="username"
          value={form.userName} onValue={userName => setForm(prev => ({ ...prev, userName }))} />
        <AuthField id="email" type="email" label="Email address" autoComplete="email" placeholder=""
          value={form.email} onValue={email => setForm(prev => ({ ...prev, email }))} />
        <div className="grid gap-5 sm:grid-cols-2">
          <AuthField id="password" type="password" label="Password" autoComplete="new-password"
            value={form.password} onValue={password => setForm(prev => ({ ...prev, password }))} />
          <AuthField id="confirmPassword" type="password" label="Confirm password" autoComplete="new-password"
            value={form.confirmPassword} onValue={confirmPassword => setForm(prev => ({ ...prev, confirmPassword }))} />
        </div>
        <label className="flex min-h-11 cursor-pointer items-start gap-2.5 text-sm">
          <input type="checkbox" name="subscribeToNewsletter" autoComplete="off"
            aria-labelledby="newsletter-label"
            checked={form.subscribeToNewsletter}
            onChange={event => {
              const subscribeToNewsletter = event.target.checked;
              setForm(prev => ({ ...prev, subscribeToNewsletter }));
            }}
            className="mt-0.5 size-4 shrink-0 accent-indigo-600 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500" />
          <span id="newsletter-label" className="block font-medium text-slate-700 dark:text-slate-300">
            Email me about new models and ways to save on compute.
          </span>
        </label>
      </AuthForm>
    </AuthLayout>
  );
};
