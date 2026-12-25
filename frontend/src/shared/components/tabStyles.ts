export const tabListStyle = "flex flex-wrap gap-1 border-b border-slate-200 sm:gap-4 dark:border-slate-700";

export const tabStyle = (selected: boolean) =>
  `flex items-center gap-1.5 border-b-2 px-1.5 py-3 text-xs font-medium sm:px-3 sm:text-sm ${selected
    ? "border-indigo-500 text-indigo-700 dark:text-indigo-300"
    : "border-transparent text-slate-600 hover:text-indigo-600 dark:text-slate-300 dark:hover:text-indigo-300"}`;
