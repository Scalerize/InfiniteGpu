import type { LucideIcon } from "lucide-react";
import { Message } from "./Message";

interface MeasurementGridProps {
  items: { icon: LucideIcon; title: string; value: string; description: string }[];
  loading: boolean;
  failed: boolean;
  hasData: boolean;
}

export function MeasurementGrid({ items, loading, failed, hasData }: MeasurementGridProps) {
  return (
    <>
      {failed && <Message variant={hasData ? "warning" : "danger"}>
        {hasData ? "Couldn’t refresh. Showing the last available measurements." : "Couldn’t load measurements. Check your connection."}
      </Message>}
      <dl className="divide-y divide-slate-200 tabular-nums dark:divide-slate-700" aria-busy={loading}>
        {items.map(({ icon: Icon, title, value, description }) =>
          <div key={title} className="grid gap-1 py-2.5 first:pt-0 last:pb-0 @md:grid-cols-[7rem_1fr] @md:gap-4">
            <dt className="flex items-center gap-2 self-start text-slate-600 dark:text-slate-300">
              <Icon size={16} aria-hidden />{title}
            </dt>
            <dd className="flex min-w-0 flex-wrap items-baseline justify-between gap-x-4 gap-y-1 [overflow-wrap:anywhere]">
              <span className="font-medium">{value}</span>
              {description && <span className="text-[13px] text-slate-600 dark:text-slate-300">{description}</span>}
            </dd>
          </div>)}
      </dl>
    </>
  );
}
