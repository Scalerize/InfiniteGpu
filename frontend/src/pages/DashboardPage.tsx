import { ProviderThroughputCard } from "../features/provider/components/ProviderThroughputCard";
import { RequestorIntakeCard } from "../features/requestor/components/RequestorIntakeCard";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export const DashboardPage = () => (
  <WorkspacePage
    title="Dashboard"
    description="Check this PC, manage sharing and follow network activity."
  >
    <section className="grid gap-6 xl:grid-cols-2">
      <ProviderThroughputCard />
      <RequestorIntakeCard />
    </section>
  </WorkspacePage>
);
