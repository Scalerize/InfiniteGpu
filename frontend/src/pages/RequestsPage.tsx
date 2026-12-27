import { host } from "../shared/host";
import { useState } from "react";
import { Plus } from "lucide-react";
import { useAuthStore } from "../features/auth/stores/authStore";
import { NewTaskRequestDialog } from "../features/requestor/components/NewTaskRequestDialog";
import { RequestHistoryPanel } from "../features/requestor/components/RequestHistoryPanel";
import { primaryButton } from "../features/requestor/components/request/formStyles";
import type { Mode } from "../features/requestor/requestDraft";
import type { AdapterSource } from "../features/requestor/types";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export function RequestsPage() {
  const account = useAuthStore(state => state.user?.id);
  return <RequestsWorkspace key={account} />;
}

function RequestsWorkspace() {
  const [dialog, setDialog] = useState<{ adapter?: AdapterSource; mode?: Mode } | null>(null);
  const create = host.canCreate && <button type="button" className={`inline-flex items-center gap-2 ${primaryButton}`}
    onClick={() => setDialog({})}>
    <Plus size={16} aria-hidden /> New request
  </button>;

  return <WorkspacePage title="Requests" description={host.canCreate ? "Run models on your devices or use the InfiniteGPU network." : "Track your requests and download results."} actions={create}>
    <RequestHistoryPanel onResume={(adapter, mode) => setDialog({ adapter, mode })} />
    {host.canCreate && dialog && <NewTaskRequestDialog open {...dialog} onDismiss={() => setDialog(null)} />}
  </WorkspacePage>;
}
