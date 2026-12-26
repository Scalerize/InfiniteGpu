export const pageSize = 100;

export function nextPage(rows: unknown[], _pages: unknown, skip: number) {
  return rows.length >= pageSize ? skip + rows.length : undefined;
}

export { flattenPages } from "../../../shared/utils/flattenPages.ts";

export const requestKeys = {
  lists: ["requestor", "tasks", "my"] as const,
  account: (owner: string) => [...requestKeys.lists, owner] as const,
  tasks: (owner: string, status?: string) => [...requestKeys.account(owner), status ?? "all"] as const,
  detail: (owner: string, taskId: string) => [...requestKeys.account(owner), taskId, "detail"] as const,
  subtasks: (owner: string) => ["requestor", "subtasks", owner] as const,
  work: (owner: string, taskId: string) => [...requestKeys.subtasks(owner), taskId] as const,
  timeline: (owner: string, taskId: string, workId: string) => [...requestKeys.work(owner, taskId), "timeline", workId] as const,
  activity: (owner: string) => ["requestor", "progress", owner] as const,
  progress: (owner: string, taskId: string) => [...requestKeys.activity(owner), taskId] as const,
};
