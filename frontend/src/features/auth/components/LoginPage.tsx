import { host } from "../../../shared/host";
import { AuthField, AuthForm } from "./AuthForm";
import { type FormEvent, useMemo, useState } from 'react';
import { Link, Navigate } from 'react-router-dom';
import { useAccountSession } from '../useAccountSession';
import { login } from '../api';
import { AuthLayout } from './AuthLayout';
import { useAuthStore } from '../stores/authStore';

interface LoginFormState {
  email: string;
  password: string;
}

const DEFAULT_FORM: LoginFormState = {
  email: '',
  password: ''
};

export const LoginPage = () => {
  const [form, setForm] = useState<LoginFormState>(DEFAULT_FORM);
  const [error, setError] = useState<string | null>(null);

  const user = useAuthStore(state => state.user);
  const mutation = useAccountSession(login, setError);

  const submitHandler = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    setError(null);

    if (!form.email.trim() || !form.password) {
      setError('Email and password are required.');
      return;
    }

    mutation.mutate({ email: form.email.trim().toLowerCase(), password: form.password });
  };

  const footerHint = useMemo(
    () => (
      <>
        Don't have an account yet?{' '}
        <Link to="/auth/register" className="font-semibold text-indigo-600 hover:text-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300">
          Create one
        </Link>
      </>
    ),
    []
  );

  if (user) {
    return <Navigate to="/" replace />;
  }

  return (
    <AuthLayout
      title="Welcome back"
      subtitle={host.mobile ? "Sign in to use Studio and track your tasks." : "Sign in to run models or share your device."}
      footerHint={footerHint}
    >
      <AuthForm submit="Sign in" submitting="Signing in…" busy={mutation.isPending}
        error={error} onEdit={() => setError(null)} onSubmit={submitHandler}>
        <AuthField id="email" type="email" label="Email address" autoComplete="email"
          value={form.email} onValue={email => setForm(prev => ({ ...prev, email }))} />
        <AuthField id="password" type="password" label="Password" autoComplete="current-password"
          value={form.password} onValue={password => setForm(prev => ({ ...prev, password }))}
          action={<Link to="/auth/forgot-password" className="text-indigo-600 hover:text-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300">
            Forgot password?
          </Link>} />
      </AuthForm>
    </AuthLayout>
  );
};
