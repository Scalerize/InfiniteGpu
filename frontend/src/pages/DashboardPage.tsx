import { ProviderThroughputCard } from "../features/provider/components/ProviderThroughputCard";
import { RequestorIntakeCard } from "../features/requestor/components/RequestorIntakeCard";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export const DashboardPage = () => (
  <WorkspacePage title="Dashboard" description="See how your devices and the InfiniteGPU network are performing.">
    <div className="@container space-y-6">
      <ProviderThroughputCard />
      <RequestorIntakeCard />
    </div>
  </WorkspacePage>
);
