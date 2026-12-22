import { Message } from "./Message";
interface PageActionsProps {
  query: {
    data?: unknown;
    hasNextPage: boolean;
    isFetchingNextPage: boolean;
    isFetchNextPageError: boolean;
    isError: boolean;
    isFetching: boolean;
    fetchNextPage: () => Promise<unknown>;
    refetch: () => Promise<unknown>;
  };
  label: string;
}

export function PageActions({ query, label }: PageActionsProps) {
  if (!query.hasNextPage && !query.isError) return null;
  const next = !query.isError || query.isFetchNextPageError;
  return (
    <div className="flex flex-wrap items-center justify-center gap-3 p-3">
      {query.isError && !!query.data && <Message variant="danger" compact>
        Couldn’t refresh {label}.
      </Message>}
      <button type="button" className="rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-indigo-600 hover:bg-indigo-50 focus-visible:outline-2 focus-visible:outline-indigo-500 disabled:cursor-wait disabled:text-slate-600 dark:border-slate-700 dark:text-indigo-300 dark:hover:bg-slate-800 dark:disabled:text-slate-300"
        disabled={query.isFetching} onClick={() => void (next ? query.fetchNextPage() : query.refetch())}>
        {query.isFetchingNextPage ? "Loading…" : query.isError ? "Try again" : `Load more ${label}`}
      </button>
    </div>
  );
}
