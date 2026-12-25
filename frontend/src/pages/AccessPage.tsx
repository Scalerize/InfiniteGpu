import { Activity, Braces, KeyRound } from "lucide-react";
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
  return <WorkspacePage title="API access" description="Connect your applications to InfiniteGPU and track each run.">
    <nav aria-label="API access" className={`mb-6 ${tabListStyle}`}>
      {tabs.map(({ id, label, Icon }) => <Link key={id} to={`?tab=${id}`} aria-current={current.id === id ? "page" : undefined}
        className={tabStyle(current.id === id)}>
        <Icon size={16} className="max-sm:hidden"/>{label}
      </Link>)}
    </nav>
    <current.Panel key={account}/>
  </WorkspacePage>;
}
