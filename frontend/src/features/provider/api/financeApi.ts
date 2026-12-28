import { apiRequest } from '../../../shared/utils/apiClient';
import { DesktopBridge } from '../../../shared/services/DesktopBridge';
import { getAuthUser } from '../../auth/stores/authStore';
import { host } from '../../../shared/host';

const stripeKey = import.meta.env.VITE_STRIPE_PUBLISHABLE_KEY;
export const paymentMode = stripeKey?.startsWith('pk_live_') ? 'live'
  : stripeKey?.startsWith('pk_test_') ? 'test' : undefined;

interface LedgerPage {
  ledgerEntries: LedgerEntry[];
  nextCursor?: string | null;
}

export interface FinanceSummary extends LedgerPage {
  balance: number;
  availableBalance?: number;
  reservedUsd?: number;
  totalCredits: number;
  totalDebits: number;
  creditsLast24Hours: number;
  debitsLast24Hours: number;
  pendingBalance: number;
  withdrawableBalance: number;
  minimumSettlementUsd: number;
  nextPayout: PayoutSnapshot | null;
  previousPayout: PayoutSnapshot | null;
  generatedAtUtc: string;
  userInfo: { country: string | null; hasConnectedAccount: boolean };
}

interface PayoutSnapshot {
  reference: string;
  amount: number;
  initiatedAtUtc: string | null;
  settledAtUtc: string | null;
  entryCount: number;
  status: 'Pending' | 'Processing' | 'Completed' | 'Failed';
  needsReview: boolean;
}

interface LedgerEntry {
  entryId: string;
  kind: 'Credit' | 'Debit';
  title: string;
  detail: string | null;
  amount: number;
  occurredAtUtc: string;
  balanceAfter: number;
  taskId: string | null;
  source: string;
}

interface PaymentReceipt {
  paymentId: string;
  status: 'RequiresConfirmation' | 'Pending' | 'Paid' | 'Closed';
  clientSecret?: string | null;
}

type SettlementStatus = 'NeedsSetup' | 'Pending' | 'Processing' | 'Completed' | 'Review' | 'Failed';

const requireOwner = (userId: string) => {
  if (getAuthUser()?.id !== userId) throw new Error('Account changed');
};

export function getFinancePage(userId: string, cursor: string | null, signal: AbortSignal): Promise<FinanceSummary | LedgerPage> {
  requireOwner(userId);
  if (cursor) {
    return apiRequest<LedgerPage>(`/api/finance/ledger?cursor=${encodeURIComponent(cursor)}`, { signal });
  }
  return apiRequest<FinanceSummary>('/api/finance/summary', { signal });
}

// Retain only the operation ID while the outcome is uncertain. Retrying the same amount
// after a lost response must reconcile the previous request, including after a page reload.
const offlineIds = new Map<string, string>();

function operation(userId: string, kind: 'topup' | 'settlement', amount: number) {
  requireOwner(userId);
  const key = `infinitegpu.finance.${userId}.${kind}.${amount.toFixed(2)}`;
  let requestId = offlineIds.get(key);
  try { requestId ??= sessionStorage.getItem(key) ?? undefined; } catch { /* Private session */ }
  requestId ??= crypto.randomUUID();
  offlineIds.set(key, requestId);
  try { sessionStorage.setItem(key, requestId); } catch { /* Memory still covers retries */ }
  return {
    body: { amount, requestId },
    finish() {
      if (offlineIds.get(key) === requestId) offlineIds.delete(key);
      try {
        if (sessionStorage.getItem(key) === requestId) sessionStorage.removeItem(key);
      } catch { /* Private session */ }
    },
  };
}

export async function processTopUp(userId: string, amount: number, confirm: (secret: string) => Promise<void>) {
  requireDesktop();
  if (!paymentMode) throw new Error('Stripe is unavailable');
  const request = operation(userId, 'topup', amount);
  let receipt = await apiRequest<PaymentReceipt>('/api/finance/topup', {
    method: 'POST',
    headers: {
      'X-InfiniteGPU-Stripe-Mode': paymentMode,
    },
    body: request.body,
  });
  requireOwner(userId);
  if (receipt.paymentId !== request.body.requestId) throw new Error('Unexpected payment');
  if (receipt.status === 'RequiresConfirmation' && receipt.clientSecret) {
    await confirm(receipt.clientSecret);
    requireOwner(userId);
    receipt = await apiRequest<PaymentReceipt>(`/api/finance/topup/${receipt.paymentId}/confirm`, { method: 'POST' });
  }
  if (receipt.paymentId !== request.body.requestId ||
      (receipt.status !== 'Paid' && receipt.status !== 'Pending' && receipt.status !== 'Closed'))
    throw new Error('Unknown payment status');
  if (receipt.status !== 'Pending') request.finish();
  return receipt.status;
}

export async function setupPayout(userId: string, country?: string) {
  requireDesktop();
  requireOwner(userId);
  const { ready, url } = await apiRequest<{ ready: boolean; url?: string }>('/api/finance/connect', {
    method: 'POST',
    body: { country },
  });
  requireOwner(userId);
  if (ready) return true;
  if (!url || url.length > 4096 || !/^https:\/\/connect\.stripe\.com(?::443)?\//i.test(url))
    throw new Error('Invalid account link');
  const target = new URL(url);
  if (target.origin !== 'https://connect.stripe.com' || target.username || target.password ||
      !(await DesktopBridge.invoke<boolean>('OpenStripeConnect', { url })))
    throw new Error('Unable to open account link');
  return false;
}

export async function createSettlement(userId: string, amount: number) {
  requireDesktop();
  const request = operation(userId, 'settlement', amount);
  const receipt = await apiRequest<{ settlementId: string; status: SettlementStatus }>('/api/finance/settlement', {
    method: 'POST',
    body: request.body,
  });
  if (receipt.settlementId !== request.body.requestId) throw new Error('Unexpected settlement');
  if (receipt.status === 'Completed' || receipt.status === 'Failed') request.finish();
  return receipt.status;
}

function requireDesktop() {
  if (host.mobile) throw new Error('Payments are unavailable on this device.');
}
