import type { ReactNode } from "react";
import { PageHeader, type PageHeaderProps } from "./PageHeader";

export function WorkspacePage({ children, ...header }: PageHeaderProps & { children: ReactNode }) {
  return (
    <div className="flex h-full min-w-0 flex-col gap-5 overflow-hidden">
      <PageHeader {...header} />
      <div className="min-h-0 flex-1 overflow-y-auto">
        <div className="pb-6">{children}</div>
      </div>
    </div>
  );
}
