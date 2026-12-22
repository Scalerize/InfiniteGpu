import { Message, type MessageVariant } from "../../../shared/components/Message";
import { useLayoutEffect, useRef, type KeyboardEvent, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { DialogShell } from '../../../shared/components/DialogShell';

export interface FinanceNotice {
  message: string;
  variant: MessageVariant;
}

interface FinanceDialogProps {
  badge: string;
  icon: ReactNode;
  title: string;
  children: ReactNode;
  submitLabel: string;
  busy: boolean;
  canSubmit: boolean;
  error?: string;
  onClose: () => void;
  onSubmit: () => Promise<void>;
}

export function FinanceDialog({
  badge, icon, title, children, submitLabel, busy, canSubmit, error, onClose, onSubmit,
}: FinanceDialogProps) {
  const panel = useRef<HTMLDivElement>(null);
  const locked = useRef(false);

  useLayoutEffect(() => {
    const opener = document.activeElement;
    return () => {
      if (opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true });
    };
  }, []);

  // A disabled or replaced control loses focus while the next step is loading.
  // Never steal focus from Stripe's separate authentication frame.
  useLayoutEffect(() => {
    const root = panel.current;
    if (!root || busy || root.contains(document.activeElement) || document.activeElement instanceof HTMLIFrameElement) return;
    const field = root.querySelector<HTMLElement>('input:enabled, select:enabled, button[type=submit]:enabled')
      ?? root.querySelector<HTMLElement>('form button:enabled');
    (field ?? root).focus();
  }, [busy, submitLabel]);

  const onKeyDown = (event: KeyboardEvent) => {
    // Stripe can present an authentication frame outside the app while confirmation is running.
    if (busy) return;
    if (event.key === 'Escape') {
      event.preventDefault();
      onClose();
    }
    if (event.key !== 'Tab' || !panel.current) return;
    const elements = panel.current.querySelectorAll<HTMLElement>('button:enabled,input:enabled,select:enabled,iframe:not([tabindex="-1"])');
    const first = elements[0];
    const last = elements[elements.length - 1];
    if (document.activeElement === (event.shiftKey ? first : last)) {
      event.preventDefault();
      (event.shiftKey ? last : first)?.focus();
    }
  };

  return createPortal(
    <div ref={panel} role="dialog" className="fixed inset-0 z-50" aria-modal="true" aria-label={title} tabIndex={-1} onKeyDown={onKeyDown} data-clarity-mask="true">
      <DialogShell
        open
        title={title}
        badgeIcon={icon}
        badgeLabel={badge}
        closeLabel="Close dialog"
        onDismiss={() => { if (!locked.current) onClose(); }}
        containerClassName="md:!max-w-lg"
        contentWrapperClassName="!space-y-5 !p-5 sm:!p-7"
        closeButtonClassName={busy ? 'hidden' : undefined}
      >
        <form aria-busy={busy} className="space-y-4" onSubmit={(event) => {
          event.preventDefault();
          if (!canSubmit || busy || locked.current) return;
          locked.current = true;
          void onSubmit().finally(() => { locked.current = false; });
        }}>
          {children}
          {error && <Message variant="danger">{error}</Message>}
          <div className="flex gap-3 pt-2">
            <button type="button" disabled={busy} onClick={onClose}
              className="flex-1 rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700 transition hover:bg-slate-50 dark:border-slate-700 dark:text-slate-300 dark:hover:bg-slate-800">
              Cancel
            </button>
            <button type="submit" disabled={busy || !canSubmit}
              className="flex-1 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white transition hover:bg-indigo-700 disabled:cursor-not-allowed disabled:opacity-50 dark:hover:bg-indigo-500">
              {busy ? 'Processing…' : submitLabel}
            </button>
          </div>
        </form>
      </DialogShell>
    </div>,
    document.body,
  );
}

interface AmountInputProps {
  value: string;
  min: number;
  max?: number;
  disabled: boolean;
  onChange: (value: string) => void;
}

export function AmountInput({ value, min, max = 999999.99, disabled, onChange }: AmountInputProps) {
  return (
    <label className="block text-sm font-medium text-slate-700 dark:text-slate-300">
      Amount (USD)
      <input
        type="number" step="0.01" min={min} max={Math.min(max, 999999.99)} inputMode="decimal" required
        value={value} onChange={(event) => onChange(event.target.value)} disabled={disabled}
        className="mt-1 w-full rounded-lg border border-slate-300 px-4 py-2 font-normal tabular-nums text-slate-900 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-100"
        placeholder={min.toFixed(2)}
      />
    </label>
  );
}
