import { RequestHistoryPanel } from "../features/requestor/components/RequestHistoryPanel";
import { WorkspacePage } from "../shared/components/WorkspacePage";
import { useAuthStore } from "../features/auth/stores/authStore";

export const RequestsPage = () => {
  const account = useAuthStore(state => state.user?.id);
  return (
    <WorkspacePage
      title="Requests"
      description="Run models, follow training and download your results."
    >
      <RequestHistoryPanel key={account} />
    </WorkspacePage>
  );
};
