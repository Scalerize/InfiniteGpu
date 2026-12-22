import { useMemo, useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Landmark } from 'lucide-react';
import { taskCost } from '../../../shared/utils/taskDisplay';
import { createSettlement, setupPayout, type FinanceSummary } from '../api/financeApi';
import { AmountInput, FinanceDialog, type FinanceNotice } from './FinanceDialog';

interface SettlementDialogProps {
  userId: string;
  summary: FinanceSummary;
  onClose: (message?: FinanceNotice) => void;
  onRefresh: () => void;
}

// Stripe determines supported jurisdictions for the actual platform and account.
function residenceOptions() {
  const regions = new Intl.DisplayNames(['en'], { type: 'region' });
  const codes = `AD AE AF AG AI AL AM AO AQ AR AS AT AU AW AX AZ BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ
    CA CC CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ DE DJ DK DM DO DZ EC EE EG EH ER ES ET FI FJ FK FM FO FR
    GA GB GD GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY HK HM HN HR HT HU ID IE IL IM IN IO IQ IR IS IT JE JM JO JP
    KE KG KH KI KM KN KP KR KW KY KZ LA LB LC LI LK LR LS LT LU LV LY MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT MU MV MW MX MY MZ
    NA NC NE NF NG NI NL NO NP NR NU NZ OM PA PE PF PG PH PK PL PM PN PR PS PT PW PY QA RE RO RS RU RW
    SA SB SC SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ
    UA UG UM US UY UZ VA VC VE VG VI VN VU WF WS YE YT ZA ZM ZW`;
  return codes.split(/\s+/).map(code => ({ code, name: regions.of(code) ?? code }))
    .sort((a, b) => a.name.localeCompare(b.name, 'en'));
}

type Step = 'country' | 'connect' | 'check' | 'withdraw';
const statusMessages = {
  Completed: 'Funds transferred to Stripe. Bank arrival depends on your payout schedule.',
  Processing: 'Your payout is processing. The amount is reserved.',
  Pending: 'Your payout is pending. The amount is reserved.',
  Failed: 'The transfer failed. The reserved funds have been returned to your balance.',
  Review: 'Your payout needs review. Contact support before requesting another payout.',
};

export function SettlementDialog({ userId, summary, onClose, onRefresh }: SettlementDialogProps) {
  const { userInfo, withdrawableBalance: withdrawable, minimumSettlementUsd: minimum } = summary;
  const [step, setStep] = useState<Step>(userInfo.hasConnectedAccount ? 'check' : 'country');
  const [country, setCountry] = useState(userInfo.country?.toUpperCase() ?? '');
  const [amount, setAmount] = useState('');
  const countries = useMemo(residenceOptions, []);
  const setup = useMutation({ retry: false, mutationFn: (residence?: string) => setupPayout(userId, residence) });
  const withdrawal = useMutation({ retry: false, mutationFn: (dollars: number) => createSettlement(userId, dollars) });
  const transferring = step === 'withdraw';
  const dollars = Number(amount);
  const busy = setup.isPending || withdrawal.isPending;

  const submit = async () => {
    try {
      if (!transferring) {
        const ready = await setup.mutateAsync(step === 'country' ? country : undefined);
        setStep(ready ? 'withdraw' : 'check');
        onRefresh();
        return;
      }
      const result = await withdrawal.mutateAsync(dollars);
      if (result === 'NeedsSetup') { setStep('connect'); return; }
      onClose({
        message: statusMessages[result],
        variant: result === "Completed" ? "success" : result === "Failed" ? "danger" : result === "Review" ? "warning" : "info",
      });
    } catch { /* Preserve the amount and operation ID for reconciliation. */ }
  };

  const setupError = step === 'country'
    ? 'Could not start Stripe setup. Check your country and payout eligibility, then try again.'
    : 'Could not verify your account. Check your connection and update the desktop app if needed.';
  return (
    <FinanceDialog
      title="Withdraw your earnings" badge="New Settlement" icon={<Landmark className="h-5 w-5" />}
      onClose={() => onClose()} onSubmit={submit} busy={busy}
      submitLabel={transferring ? 'Withdraw' : step === 'check' ? 'Check setup' : 'Continue to Stripe'}
      canSubmit={transferring ? dollars >= minimum && dollars <= withdrawable :
        step !== 'country' || countries.some((item) => item.code === country)}
      error={transferring
        ? withdrawal.isError ? 'Withdrawal unconfirmed. Check your balance and pending payouts before retrying.' : undefined
        : setup.isError ? setupError : undefined}
    >
      <div className="flex flex-wrap justify-between gap-2 rounded-lg bg-slate-50 p-3 text-sm text-slate-600 dark:bg-slate-800 dark:text-slate-300">
        <span>Eligible for withdrawal</span>
        <strong className="select-text font-semibold tabular-nums text-slate-900 dark:text-slate-100">{taskCost(withdrawable)}</strong>
      </div>
      {step === 'country' && (
        <label className="block text-sm font-medium text-slate-700 dark:text-slate-300">
          Country of residence
          <select
            value={country} required disabled={busy} onChange={(event) => setCountry(event.target.value)}
            className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 font-normal text-slate-900 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-100"
          >
            <option value="">Select a country</option>
            {countries.map(({ code, name }) => <option key={code} value={code}>{name}</option>)}
          </select>
        </label>
      )}
      {transferring ? (
        <>
          <AmountInput value={amount} min={minimum} max={withdrawable} onChange={setAmount} disabled={busy} />
          <p className="text-sm text-slate-500 dark:text-slate-400">
            Your connected Stripe account will receive the funds. The minimum withdrawal is {taskCost(minimum)}.
          </p>
        </>
      ) : (
        <p role="status" className="text-sm text-slate-600 dark:text-slate-300">
          {step === 'check' && setup.data === false
            ? 'Finish setup in your browser, then check setup here. If the link expires, we’ll open a fresh one.'
            : 'Verify your payout account with Stripe. Your bank details stay with Stripe. You’ll confirm the amount here afterwards.'}
        </p>
      )}
    </FinanceDialog>
  );
}
