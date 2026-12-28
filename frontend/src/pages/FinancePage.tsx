import { host } from "../shared/host";
import { PaymentsEarningsPanel } from "../features/provider/components/PaymentsEarningsPanel";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export const FinancePage = () => (
  <WorkspacePage
    title="Payments & Earnings"
    description={host.mobile ? "Check your balance and transaction history." : "Check your balance, add funds and withdraw earnings from shared compute."}
  >
    <PaymentsEarningsPanel />
  </WorkspacePage>
);
