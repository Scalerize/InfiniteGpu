import { Activity, Braces, KeyRound } from "lucide-react";
import { Link, useSearchParams } from "react-router-dom";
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
    <nav aria-label="API access" className="mb-6 flex flex-wrap gap-1 border-b border-slate-200 sm:gap-4 dark:border-slate-700">
      {tabs.map(({ id, label, Icon }) => <Link key={id} to={`?tab=${id}`} aria-current={current.id === id ? "page" : undefined}
        className="flex items-center gap-1.5 border-b-2 border-transparent px-1.5 py-3 text-xs font-medium text-slate-600 hover:text-indigo-600 aria-[current=page]:border-indigo-500 aria-[current=page]:text-indigo-700 sm:px-3 sm:text-sm dark:text-slate-300 dark:hover:text-indigo-300 dark:aria-[current=page]:text-indigo-300">
        <Icon size={16} className="max-sm:hidden"/>{label}
      </Link>)}
    </nav>
    <current.Panel key={account}/>
  </WorkspacePage>;
}
