import type { ReactNode } from "react";
import { PageHeader } from "./PageHeader";

type WorkspacePageProps = { title: string; description: string; children: ReactNode };

export function WorkspacePage({ title, description, children }: WorkspacePageProps) {
  return (
    <div className="flex h-full min-w-0 flex-col overflow-hidden">
      <PageHeader title={title} description={description} />
      <div className="mt-6 min-h-0 flex-1 overflow-y-auto">
        <div className="pb-6">{children}</div>
      </div>
    </div>
  );
}
