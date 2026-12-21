import { displayMessage } from "../../../shared/utils/displayMessage";
import { Message } from "../../../shared/components/Message";
import { AuthField, AuthForm } from "./AuthForm";
import { type FormEvent, useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { forgotPassword } from '../api';
import { RecoveryHint } from "./RecoveryHint";
import { AuthLayout } from './AuthLayout';

export const ForgotPasswordPage = () => {
  const [email, setEmail] = useState('');
  const [isSubmitted, setIsSubmitted] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const mutation = useMutation({
    mutationFn: forgotPassword,
    gcTime: 0,
    retry: false,
    onSuccess: () => {
      setIsSubmitted(true);
      setError(null);
    },
    onError: (mutationError: unknown) => {
      setError(displayMessage(mutationError, "Unable to process request. Please try again."));
    }
  });

  const submitHandler = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    setError(null);

    if (!email.trim()) {
      setError('Email is required.');
      return;
    }

    mutation.mutate({ email: email.trim().toLowerCase() });
  };

  return (
    <AuthLayout
      title="Reset your password"
      subtitle="Enter your email address and we'll send you a link to reset your password."
      footerHint={<RecoveryHint />}
    >
      {isSubmitted ? (
        <Message variant="success">
          If an account exists with that email, we've sent you instructions to reset your password. Open the link in your email to choose a new password.
        </Message>
      ) : (
        <AuthForm submit="Send reset link" submitting="Sending…" busy={mutation.isPending}
          error={error} onEdit={() => setError(null)} onSubmit={submitHandler}>
          <AuthField id="email" type="email" label="Email address" autoComplete="email"
            value={email} onValue={setEmail} />
        </AuthForm>
      )}
    </AuthLayout>
  );
};
