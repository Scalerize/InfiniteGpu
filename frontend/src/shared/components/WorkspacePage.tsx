import type { ReactNode } from "react";
import { PageHeader } from "./PageHeader";

type WorkspacePageProps = { title: string; description?: string; actions?: ReactNode; inlineActions?: boolean; children: ReactNode };

export function WorkspacePage({ title, description, actions, inlineActions, children }: WorkspacePageProps) {
  return (
    <div className="flex h-full min-w-0 flex-col overflow-hidden">
      <PageHeader title={title} description={description} actions={actions} inlineActions={inlineActions} />
      <div className={`min-h-0 flex-1 overflow-y-auto ${description ? "mt-6" : "mt-4 md:mt-1"}`}>
        <div className="pb-6">{children}</div>
      </div>
    </div>
  );
}
