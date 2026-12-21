import { useCallback, useRef, useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { CreditCard } from 'lucide-react';
import { processTopUp } from '../api/financeApi';
import { ApiRequestError } from '../../../shared/utils/apiClient';
import { AmountInput, FinanceDialog, type FinanceNotice } from './FinanceDialog';

interface CardElement {
  update?(options: { style: Record<string, unknown> }): void;
  mount(container: HTMLElement): void;
  destroy(): void;
  on(event: 'change', callback: (state: { complete: boolean; error?: unknown }) => void): void;
  on(event: 'loaderror', callback: () => void): void;
}

interface StripeClient {
  elements(): { create(type: 'card', options: { style: Record<string, unknown> }): CardElement };
  confirmCardPayment(secret: string, data: { payment_method: { card: CardElement } }): Promise<{ error?: unknown }>;
}

declare global {
  interface Window { Stripe?: (key: string) => StripeClient }
}

let stripeScript: Promise<void> | undefined;

function loadStripe(): Promise<void> {
  if (window.Stripe) return Promise.resolve();
  if (stripeScript) return stripeScript;
  stripeScript = new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = 'https://js.stripe.com/v3/';
    script.async = true;
    script.referrerPolicy = 'no-referrer';
    const fail = () => {
      script.remove();
      stripeScript = undefined;
      reject(new Error('Payment script unavailable'));
    };
    script.onload = () => window.Stripe ? resolve() : fail();
    script.onerror = fail;
    document.head.appendChild(script);
  });
  return stripeScript;
}

interface TopUpProps {
  userId: string;
  onClose: (message?: FinanceNotice) => void;
}

export function TopUpDialog({ userId, onClose }: TopUpProps) {
  const [amount, setAmount] = useState('');
  const [complete, setComplete] = useState(false);
  const [cardError, setCardError] = useState('');
  const payment = useRef<{ client: StripeClient; card: CardElement } | null>(null);

  const mountCard = useCallback((container: HTMLDivElement | null) => {
    if (!container) return;
    let mounted = true;
    const unavailable = () => {
      if (mounted) setCardError('Stripe could not load. Check your connection and reopen this window.');
    };
    let theme: MutationObserver | undefined;
    void loadStripe().then(() => {
      if (!mounted) return;
      const key = import.meta.env.VITE_STRIPE_PUBLISHABLE_KEY;
      if (!window.Stripe || !key) { unavailable(); return; }
      const client = window.Stripe(key);
      const style = () => {
        const dark = document.documentElement.classList.contains('dark');
        return {
          base: {
            fontSize: '16px',
            color: dark ? '#f8fafc' : '#0f172a',
            fontFamily: 'system-ui, sans-serif',
            '::placeholder': { color: dark ? '#94a3b8' : '#64748b' },
          },
          invalid: { color: dark ? '#fda4af' : '#be123c' },
        };
      };
      const card = client.elements().create('card', { style: style() });
      theme = new MutationObserver(() => { if (mounted) card.update?.({ style: style() }); });
      theme.observe(document.documentElement, { attributes: true, attributeFilter: ['class'] });
      payment.current = { client, card };
      card.on('change', (event) => {
        if (!mounted) return;
        setComplete(event.complete);
        setCardError(event.error ? 'Check your card details.' : '');
      });
      card.on('loaderror', () => { if (mounted) unavailable(); });
      card.mount(container);
    }).catch(unavailable);
    return () => {
      mounted = false;
      theme?.disconnect();
      payment.current?.card.destroy();
      payment.current = null;
    };
  }, []);

  const topUp = useMutation({
    retry: false,
    mutationFn: (dollars: number) => processTopUp(userId, dollars, async (secret) => {
      const active = payment.current;
      if (!active) throw new Error('Card unavailable');
      const response = await active.client.confirmCardPayment(secret, { payment_method: { card: active.card } });
      if (response.error) throw new Error('Card confirmation failed');
    }),
  });
  const submit = async () => {
    try {
      const result = await topUp.mutateAsync(Number(amount));
      const notice = {
        Paid: 'Payment confirmed. Your balance has been updated.',
        Pending: 'Payment pending. Your balance will update when Stripe confirms the payment.',
        Closed: 'The previous payment is closed. Review the ledger before starting another top-up.',
      };
      onClose({ message: notice[result], variant: result === "Paid" ? "success" : result === "Closed" ? "warning" : "info" });
    } catch { /* The dialog remains open for a retry with the same operation ID. */ }
  };

  const paymentError = topUp.error instanceof ApiRequestError && topUp.error.status === 503 &&
    topUp.error.code === 'stripe_mode_unavailable'
    ? 'Payments are temporarily unavailable during an update. Please try again later.'
    : 'Payment unconfirmed. Check your ledger before trying the same amount again.';

  return (
    <FinanceDialog
      badge="Top Up Balance" title="Add funds to your account" icon={<CreditCard className="h-5 w-5" />}
      onClose={() => onClose()} onSubmit={submit} busy={topUp.isPending}
      submitLabel={Number(amount) >= 1 ? `Pay $${Number(amount).toFixed(2)}` : 'Top Up'}
      canSubmit={complete && !cardError && Number(amount) >= 1}
      error={cardError || (topUp.isError ? paymentError : undefined)}
    >
      <AmountInput value={amount} min={1} disabled={topUp.isPending} onChange={setAmount} />
      <div>
        <p className="mb-1 text-sm font-medium text-slate-700 dark:text-slate-300">Card information</p>
        <div ref={mountCard} className="min-h-11 rounded-lg border border-slate-300 bg-white px-3 py-3 dark:border-slate-700 dark:bg-slate-800" />
        <p className="mt-2 text-xs text-slate-500 dark:text-slate-400">
          Stripe handles your card details. Your bank may ask you to verify the payment.
        </p>
      </div>
    </FinanceDialog>
  );
}
