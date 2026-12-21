import { PaymentsEarningsPanel } from "../features/provider/components/PaymentsEarningsPanel";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export const FinancePage = () => (
  <WorkspacePage
    title="Payments & Earnings"
    description="Check your balance, add funds and withdraw earnings from shared compute."
  >
    <PaymentsEarningsPanel />
  </WorkspacePage>
);
