import { PageActions } from "../../../shared/components/PageActions";
import { host } from "../../../shared/host";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import type { FinanceNotice } from "./FinanceDialog";
import { useState } from 'react';
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { ArrowDownLeft, ArrowUpRight } from 'lucide-react';
import { formatUtcToLocal } from '../../../shared/utils/dateTime';
import { taskCost } from '../../../shared/utils/taskDisplay';
import { useAuthStore } from '../../auth/stores/authStore';
import { getFinancePage } from '../api/financeApi';
import { TopUpDialog } from './TopUpDialog';
import { SettlementDialog } from './SettlementDialog';
import { WalletSummary } from './WalletSummary';

export const PaymentsEarningsPanel = () => {
  const userId = useAuthStore((state) => state.user?.id);
  return userId ? <AccountPanel key={userId} userId={userId} /> : null;
};

function AccountPanel({ userId }: { userId: string }) {
  const [dialog, setDialog] = useState<'topup' | 'settlement' | null>(null);
  const [notice, setNotice] = useState<FinanceNotice>();
  const queryClient = useQueryClient();
  const queryKey = ['financeSummary', userId] as const;
  const history = useInfiniteQuery({
    queryKey,
    initialPageParam: null as string | null,
    queryFn: ({ pageParam, signal }) => getFinancePage(userId, pageParam, signal),
    getNextPageParam: page => page.nextCursor,
    refetchInterval: 30000,
    gcTime: 0,
  });

  const first = history.data?.pages[0];
  const financeSummary = first && 'balance' in first ? first : undefined;
  const error = history.isError && !history.isFetchNextPageError;
  const refresh = () => { void queryClient.invalidateQueries({ queryKey, exact: true }); };
  const close = (message?: FinanceNotice) => {
    setDialog(null);
    setNotice(message);
    refresh();
  };

  if (history.isLoading) {
    return (
      <div className="flex items-center justify-center h-64">
        <LoadingText>Loading financial data…</LoadingText>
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

  const { creditsLast24Hours, debitsLast24Hours, nextPayout } = financeSummary;
  const ledgerEntries = history.data?.pages.flatMap(page => page.ledgerEntries) ?? [];
  return (
    <>
      <div className="space-y-5 sm:space-y-6" data-clarity-mask="true">
        <WalletSummary summary={financeSummary} stale={error}
          onTopUp={() => setDialog('topup')} onWithdraw={() => setDialog('settlement')} />
        {notice && <Message variant={notice.variant}>{notice.message}</Message>}
        {nextPayout?.needsReview && <Message variant="warning">
          Your pending payout needs review. Contact support before requesting another payout.
        </Message>}
        {error && <Message variant="danger">
          Balance may be out of date. <button type="button" className="font-semibold underline" onClick={refresh}>Refresh</button>
        </Message>}

        <section aria-labelledby="ledger-heading" className="relative rounded-xl border border-slate-200 bg-white p-4 shadow-sm sm:p-6 dark:border-slate-700 dark:bg-slate-900">
          <header className="flex flex-wrap items-baseline justify-between gap-3 border-b border-slate-100 pb-4 dark:border-slate-700">
            <h3 id="ledger-heading" className="text-lg font-semibold text-slate-900 dark:text-slate-100">Credits & debits</h3>
            <div className="flex flex-wrap items-baseline gap-x-4 gap-y-1 text-sm tabular-nums">
              <span className="text-slate-600 dark:text-slate-400">Last 24 hours</span>
              <span className="select-text font-semibold text-emerald-700 dark:text-emerald-400">
                <span className="sr-only">Credits </span>+{taskCost(creditsLast24Hours)}
              </span>
              <span className="select-text font-semibold text-rose-700 dark:text-rose-400">
                <span className="sr-only">Debits </span>-{taskCost(debitsLast24Hours)}
              </span>
            </div>
          </header>

          <ul className="divide-y divide-slate-100 dark:divide-slate-700">
            {ledgerEntries.map((entry) => {
              const credit = entry.kind === 'Credit';
              const Direction = credit ? ArrowDownLeft : ArrowUpRight;
              return (
                <li key={`${entry.source}-${entry.entryId}`} className="flex items-start gap-4 py-4 last:pb-0">
                  <div className={`hidden size-10 shrink-0 items-center justify-center rounded-full sm:flex ${
                    credit ? 'bg-emerald-50 text-emerald-700 dark:bg-emerald-950/50 dark:text-emerald-400'
                      : 'bg-rose-50 text-rose-700 dark:bg-rose-950/50 dark:text-rose-400'
                  }`}>
                    <Direction aria-hidden className="size-5" />
                  </div>
                  <div className="min-w-0 flex-1 space-y-1.5 text-xs text-slate-600 [overflow-wrap:anywhere] dark:text-slate-400">
                    <div className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1 text-sm font-semibold">
                      <span className="text-slate-800 dark:text-slate-100">{entry.title}</span>
                      <span className={`select-text tabular-nums ${credit ? 'text-emerald-700 dark:text-emerald-400' : 'text-rose-700 dark:text-rose-400'}`}>
                        <span className="sr-only">{entry.kind} </span>{credit ? '+' : '-'}{taskCost(entry.amount)}
                      </span>
                    </div>
                    <div className="flex flex-wrap justify-between gap-x-3 gap-y-1">
                      <time dateTime={entry.occurredAtUtc}>
                        {formatUtcToLocal(entry.occurredAtUtc, {
                          hour: '2-digit', minute: '2-digit', day: '2-digit', month: 'short',
                        })}
                      </time>
                      {Number.isFinite(entry.balanceAfter) && (
                        <span className="select-text tabular-nums">Balance after {taskCost(entry.balanceAfter)}</span>
                      )}
                    </div>
                    <div className="flex select-text flex-wrap gap-x-6 gap-y-1">
                      {entry.detail && <p>{entry.detail}</p>}
                      <p>Entry ID {entry.entryId}</p>
                    </div>
                  </div>
                </li>
              );
            })}
          </ul>
          {!ledgerEntries.length && <p className="pt-4 text-sm text-slate-600 dark:text-slate-400">No transactions yet.</p>}
          {!error && <PageActions query={history} label="transactions" />}
        </section>
      </div>

      {!host.mobile && dialog === 'topup' && <TopUpDialog userId={userId} onClose={close} />}
      {!host.mobile && dialog === 'settlement' && (
        <SettlementDialog userId={userId} summary={financeSummary} onClose={close} onRefresh={refresh} />
      )}
    </>
  );
}
