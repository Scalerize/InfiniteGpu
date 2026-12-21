import { displayMessage } from "../../../shared/utils/displayMessage";
import { Message } from "../../../shared/components/Message";
import { AuthField, AuthForm } from "./AuthForm";
import { type FormEvent, useState, useEffect } from 'react';
import { Link, useLocation, useNavigate } from 'react-router-dom';
import { useMutation } from '@tanstack/react-query';
import { resetPassword } from '../api';
import { DesktopBridge } from "../../../shared/services/DesktopBridge";
import { useAuthStore } from '../stores/authStore';
import { RecoveryHint } from "./RecoveryHint";
import { AuthLayout } from './AuthLayout';

export const ResetPasswordPage = () => {
  const { pathname, search, hash } = useLocation();
  const navigate = useNavigate();
  const [{ email, token }] = useState(() => {
    const fragment = new URLSearchParams(hash.slice(1));
    const values = fragment.has('token') ? fragment : new URLSearchParams(search);
    return { email: values.get('email'), token: values.get('token') };
  });

  const [newPassword, setNewPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState(false);

  useEffect(() => {
    if (hash || search) void navigate(pathname, { replace: true });
  }, [hash, search, navigate, pathname]);

  useEffect(() => {
    if (!success || !DesktopBridge.isAvailable()) return;
    const timer = window.setTimeout(() => { void navigate('/auth/login', { replace: true }); }, 3000);
    return () => window.clearTimeout(timer);
  }, [success, navigate]);

  const mutation = useMutation({
    gcTime: 0,
    retry: false,
    mutationFn: () => resetPassword({ email: email!, token: token!, newPassword }),
    onSuccess: () => {
      const current = useAuthStore.getState();
      if (current.user?.email?.toLowerCase() === email?.toLowerCase()) current.clearAuth();
      setSuccess(true);
      setError(null);
      setNewPassword('');
      setConfirmPassword('');
    },
    onError: (mutationError: unknown) => {
      setError(displayMessage(mutationError, "Unable to reset password. Please try again."));
    }
  });

  const isDisabled = mutation.isPending || success || !email || !token;

  const submitHandler = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    setError(null);

    if (!newPassword || !confirmPassword) {
      setError('Please enter and confirm your new password.');
      return;
    }

    if (newPassword !== confirmPassword) {
      setError('Passwords do not match.');
      return;
    }

    if (newPassword.length < 8) {
      setError('Password must be at least 8 characters long.');
      return;
    }

    if (!isDisabled) mutation.mutate();
  };

  if (!email || !token) {
    return (
      <AuthLayout title="This link is incomplete" subtitle="Request a new link to reset your password." footerHint={<RecoveryHint />}>
        <Message variant="danger">This reset link is missing the email address or reset code.</Message>
        <Link to="/auth/forgot-password" className="mt-4 flex justify-center rounded-xl bg-indigo-600 px-4 py-3 text-center text-sm font-semibold text-white hover:bg-indigo-500 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500">
          Request reset link
        </Link>
      </AuthLayout>
    );
  }

  if (success) {
    return (
      <AuthLayout
        title="Password reset successful"
        subtitle="Your new password is ready to use."
        footerHint={<RecoveryHint />}
      >
        <Message variant="success">
          {DesktopBridge.isAvailable() ? "Password reset successfully. Redirecting to login..." : "You can close this tab and sign in to InfiniteGPU with your new password."}
        </Message>
      </AuthLayout>
    );
  }

  return (
    <AuthLayout
      title="Set new password"
      subtitle="Please enter your new password below."
      footerHint={<RecoveryHint />}
    >
      <AuthForm submit="Reset password" submitting="Resetting…" busy={isDisabled}
        error={error} onEdit={() => setError(null)} onSubmit={submitHandler}>
        <AuthField id="newPassword" type="password" label="New Password" autoComplete="new-password"
          value={newPassword} onValue={setNewPassword} />
        <AuthField id="confirmPassword" type="password" label="Confirm Password" autoComplete="new-password"
          value={confirmPassword} onValue={setConfirmPassword} />
      </AuthForm>
    </AuthLayout>
  );
};
