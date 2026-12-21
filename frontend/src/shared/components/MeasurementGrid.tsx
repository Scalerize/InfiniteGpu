import type { LucideIcon } from "lucide-react";
import { Message } from "./Message";

type Measurement = {
  icon: LucideIcon;
  title: string;
  value: string;
  description: string;
};

interface MeasurementGridProps {
  items: Measurement[];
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
      <div className="grid gap-4 sm:grid-cols-2 sm:[&>:last-child:nth-child(odd)]:col-span-2" aria-busy={loading}>
        {items.map(({ icon: Icon, ...item }) =>
          <StatCard key={item.title} icon={<Icon className="h-5 w-5" />} {...item} />)}
      </div>
    </>
  );
}

type StatCardProps = {
  icon: React.ReactNode;
  title: string;
  value: string;
  description: string;
};

const StatCard = ({ icon, title, value, description }: StatCardProps) => (
  <div className="flex items-start gap-3 rounded-lg border border-slate-100 bg-slate-50 p-4 dark:border-slate-700 dark:bg-slate-800">
    <div className="flex h-10 w-10 shrink-0 items-center justify-center rounded-full bg-indigo-500/10 text-indigo-600 dark:bg-indigo-950/50 dark:text-indigo-400">
      {icon}
    </div>
    <div className="min-w-0 space-y-1 [overflow-wrap:anywhere]">
      <p className="text-xs font-semibold uppercase tracking-wide text-slate-600 dark:text-slate-300">{title}</p>
      <p className="text-lg font-semibold tabular-nums text-slate-900 dark:text-slate-100">{value}</p>
      <p className="text-xs text-slate-600 dark:text-slate-300">{description}</p>
    </div>
  </div>
);
