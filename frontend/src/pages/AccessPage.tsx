import { host } from "../shared/host";
import { useState } from "react";
import { KeyDialog } from "../features/access/components/KeyDialog";
import { NewTaskRequestDialog } from "../features/requestor/components/NewTaskRequestDialog";
import { primaryButton } from "../features/requestor/components/request/formStyles";
import { Activity, Braces, KeyRound, Plus } from "lucide-react";
import { Link, useSearchParams } from "react-router-dom";
import { tabListStyle, tabStyle } from "../shared/components/tabStyles";
import { WorkspacePage } from "../shared/components/WorkspacePage";
import { useAuthStore } from "../features/auth/stores/authStore";
import { KeyList } from "../features/access/components/KeyList";
import { TemplateList } from "../features/access/components/TemplateList";
import { ActivityList } from "../features/access/components/ActivityList";

const tabs = [
  { id: "templates", label: "Templates", Icon: Braces, Panel: TemplateList },
  { id: "keys", label: "API keys", Icon: KeyRound, Panel: KeyList },
  { id: "activity", label: "Activity", Icon: Activity, Panel: ActivityList },
];

export function AccessPage() {
  const account = useAuthStore(state => state.user?.id);
  const [search] = useSearchParams();
  const current = tabs.find(tab => tab.id === search.get("tab")) ?? tabs[0];
  const [creating, setCreating] = useState(false);
  const close = () => setCreating(false);
  const create = (current.id === "keys" || (current.id === "templates" && host.canCreate)) && (
    <button type="button" className={`inline-flex items-center gap-2 ${primaryButton}`} onClick={() => setCreating(true)}>
      <Plus size={16} aria-hidden /> {current.id === "keys" ? "Create API key" : "New template"}
    </button>
  );
  return <WorkspacePage title="API access" actions={create || undefined} description="Connect your applications to InfiniteGPU and track each run.">
    <nav aria-label="API access" className={`mb-6 ${tabListStyle}`}>
      {tabs.map(({ id, label, Icon }) => <Link key={id} to={`?tab=${id}`} aria-current={current.id === id ? "page" : undefined}
        className={tabStyle(current.id === id)}>
        <Icon size={16} className="max-sm:hidden"/>{label}
      </Link>)}
    </nav>
    <current.Panel key={account}/>
    {creating && current.id === "keys" && <KeyDialog key={account} onDismiss={close} />}
    {host.canCreate && creating && current.id === "templates" && <NewTaskRequestDialog key={account} open template onDismiss={close} />}
  </WorkspacePage>;
}
