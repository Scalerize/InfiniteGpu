import { SummaryCard } from "../../../shared/components/SummaryCard";
import { Message } from "../../../shared/components/Message";
import type { FinanceNotice } from "./FinanceDialog";
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ArrowDownLeft, ArrowUpRight, PiggyBank, Wallet, Plus } from 'lucide-react';
import { formatUtcToLocal } from '../../../shared/utils/dateTime';
import { useAuthStore } from '../../auth/stores/authStore';
import { getFinanceSummary } from '../api/financeApi';
import { TopUpDialog } from './TopUpDialog';
import { SettlementDialog } from './SettlementDialog';

const dollar = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD', maximumFractionDigits: 6 });

export const PaymentsEarningsPanel = () => {
  const userId = useAuthStore((state) => state.user?.id);
  return userId ? <AccountPanel key={userId} userId={userId} /> : null;
};

function AccountPanel({ userId }: { userId: string }) {
  const [dialog, setDialog] = useState<'topup' | 'settlement' | null>(null);
  const [notice, setNotice] = useState<FinanceNotice>();
  const queryClient = useQueryClient();
  const queryKey = ['financeSummary', userId] as const;
  const { data: financeSummary, isLoading, error } = useQuery({
    queryKey,
    queryFn: ({ signal }) => getFinanceSummary(userId, signal),
    refetchInterval: 30000,
    gcTime: 0,
  });

  const refresh = () => { void queryClient.invalidateQueries({ queryKey, exact: true }); };
  const close = (message?: FinanceNotice) => {
    setDialog(null);
    setNotice(message);
    refresh();
  };

  if (isLoading) {
    return (
      <div className="flex items-center justify-center h-64">
        <div className="text-slate-500 dark:text-slate-400">Loading financial data...</div>
      </div>
    );
  }

  if (error && !financeSummary) {
    return (
      <div className="flex items-center justify-center h-64">
        <Message variant="danger">Balance unavailable. <button type="button" onClick={refresh} className="font-semibold underline">Retry</button></Message>
      </div>
    );
  }

  if (!financeSummary) {
    return null;
  }

  const { minimumSettlementUsd: minimum, withdrawableBalance: available, nextPayout, ledgerEntries } = financeSummary;
  const ready = Number.isFinite(available) && Number.isFinite(minimum);
  return (
    <>
      <div className="space-y-8" data-clarity-mask="true">
        <section className="grid gap-6 md:grid-cols-2 xl:grid-cols-4">
          <SummaryCard
            icon={<Wallet className="h-5 w-5 text-indigo-500" />}
            title="Available balance"
            value={dollar.format(financeSummary.balance)}
            helper="Current account balance"
            action={
              <button
                onClick={() => setDialog('topup')}
                disabled={!ready || !!error}
                className="mt-2 flex items-center gap-1 text-xs font-medium text-indigo-600 transition hover:text-indigo-700 disabled:cursor-not-allowed disabled:opacity-50 dark:text-indigo-400 dark:hover:text-indigo-300"
              >
                <Plus className="h-3 w-3" />
                Top Up
              </button>
            }
          />
          <SummaryCard
            icon={<ArrowUpRight className="h-5 w-5 text-emerald-500" />}
            title="Credits"
            value={dollar.format(financeSummary.creditsLast24Hours)}
            helper="Last 24 hours"
          />
          <SummaryCard
            icon={<ArrowDownLeft className="h-5 w-5 text-rose-500" />}
            title="Debits"
            value={dollar.format(financeSummary.debitsLast24Hours)}
            helper="Last 24 hours"
          />
          <SummaryCard
            icon={<PiggyBank className="h-5 w-5 text-amber-500" />}
            title="Next payout"
            value={nextPayout ? `$${nextPayout.amount.toFixed(2)}` : '$0.00'}
            helper={ready ? `$${available.toFixed(2)} available · $${minimum} minimum` : 'Payouts unavailable'}
            action={
              <button
                onClick={() => setDialog('settlement')}
                disabled={!ready || !!error || available < minimum}
                className="mt-2 flex items-center gap-1 text-xs font-medium text-emerald-600 hover:text-emerald-700 transition disabled:opacity-50 disabled:cursor-not-allowed dark:text-emerald-400 dark:hover:text-emerald-300"
              >
                <Plus className="h-3 w-3" />
                New Settlement
              </button>
            }
          />
        </section>
        {notice && <Message variant={notice.variant}>{notice.message}</Message>}
        {nextPayout?.needsReview && <Message variant="warning">
          Your pending payout needs review. Contact support before requesting another payout.
        </Message>}
        {error && <Message variant="danger">
          Balance may be out of date. <button type="button" className="font-semibold underline" onClick={refresh}>Refresh</button>
        </Message>}

      <div className="grid gap-6">
        <section className="space-y-4 rounded-xl border border-slate-200 bg-white p-6 shadow-sm dark:border-slate-700 dark:bg-slate-900">
          <header className="flex flex-col gap-1">
            <span className="text-sm font-semibold uppercase tracking-wide text-indigo-500 dark:text-indigo-400">Ledger</span>
            <div className="flex items-baseline justify-between gap-3">
              <h3 className="text-xl font-semibold text-slate-900 dark:text-slate-100">Credits & debits</h3>
            </div>
          </header>

          <ul className="divide-y divide-slate-100 dark:divide-slate-700">
            {ledgerEntries.map((entry) => {
              const isCredit = entry.kind === 'Credit';
              return (
                <li key={`${entry.source}-${entry.entryId}`} className="flex flex-wrap items-center gap-4 py-4">
                  <div
                    className={`flex h-11 w-11 items-center justify-center rounded-full ${
                      isCredit ? 'bg-emerald-50 text-emerald-600 dark:bg-emerald-950/50 dark:text-emerald-400' : 'bg-rose-50 text-rose-600 dark:bg-rose-950/50 dark:text-rose-400'
                    }`}
                  >
                    {isCredit ? <ArrowDownLeft className="h-5 w-5" /> : <ArrowUpRight className="h-5 w-5" />}
                  </div>

                  <div className="flex min-w-0 flex-1 flex-col">
                    <div className="flex flex-wrap items-center justify-between gap-2">
                      <span className="truncate text-sm font-semibold text-slate-800 dark:text-slate-200">{entry.title}</span>
                    </div>
                    <p className="break-all text-sm text-slate-500 dark:text-slate-400">{entry.detail}</p>
                    <div className="mt-2 flex flex-wrap items-center gap-4 text-xs text-slate-500 dark:text-slate-400">
                      <span className="break-all rounded-xl border border-slate-200 px-3 py-1 dark:border-slate-700">Entry ID {entry.entryId}</span>
                    </div>
                  </div>

                  <div className="flex flex-col items-end gap-0.5">
                    <span
                      className={`text-sm font-semibold ${isCredit ? 'text-emerald-600 dark:text-emerald-400' : 'text-rose-600 dark:text-rose-400'}`}
                    >
                      {isCredit ? '+' : '-'}{dollar.format(entry.amount)}
                    </span>
                    <span className="text-xs text-slate-400 dark:text-slate-500">
                      {formatUtcToLocal(entry.occurredAtUtc, {
                        hour: '2-digit',
                        minute: '2-digit',
                        day: '2-digit',
                        month: 'short'
                      })}
                    </span>
                  </div>
                </li>
              );
            })}
          </ul>
          {!ledgerEntries.length && <p className="text-sm text-slate-500 dark:text-slate-400">No transactions yet.</p>}
        </section>
      </div>
      </div>

      {dialog === 'topup' && <TopUpDialog userId={userId} onClose={close} />}
      {dialog === 'settlement' && (
        <SettlementDialog userId={userId} summary={financeSummary} onClose={close} onRefresh={refresh} />
      )}
    </>
  );
}
