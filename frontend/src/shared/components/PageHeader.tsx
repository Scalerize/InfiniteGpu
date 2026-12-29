import type { ReactNode } from "react";

export interface PageHeaderProps {
  title: string;
  description: string;
  actions?: ReactNode;
}

export function PageHeader({ title, description, actions }: PageHeaderProps) {
  return (
    <header className="@container shrink-0">
      <div className="grid grid-cols-[minmax(0,1fr)_auto] items-center gap-x-3 @md:gap-x-6">
        <div className="contents @md:block">
          <h2 className="text-2xl font-semibold text-slate-900 dark:text-white">{title}</h2>
          <p className="col-span-full row-start-2 mt-1 text-sm md:mt-2 md:text-base text-slate-600 dark:text-slate-300">{description}</p>
        </div>
        {actions && <div className="col-start-2 row-start-1 max-w-[52cqw] @md:max-w-[44cqw]">{actions}</div>}
      </div>
    </header>
  );
}
