import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useAuthStore } from "../auth/stores/authStore";
import { changeTemplate, issueKey, listActivity, listKeys, listTemplates, readTemplate, revokeKey } from "./api";
import type { IssuedKey, KeyOptions, Page } from "./contracts";

export const accessKey = (owner: string) => ["api-access", owner] as const;
function useAccessKey() {
  const owner = useAuthStore(state => state.user?.id);
  return accessKey(owner ?? "");
}

function useIndex<T>(name: string, fetch: (offset: number, signal: AbortSignal) => Promise<Page<T>>,
  enabled: boolean, filter?: string, key?: string) {
  const root = useAccessKey();
  return useInfiniteQuery({
    queryKey: [...root, name, filter, key],
    initialPageParam: 0,
    enabled: !!root[1] && enabled,
    queryFn: ({ pageParam, signal }) => fetch(pageParam, signal),
    getNextPageParam: page => page.next,
    select: data => data.pages.flatMap(page => page.items),
    staleTime: 15_000, gcTime: 30_000, retry: 1,
    refetchInterval: name === "activity" ? 15_000 : false,
  });
}
export function useApiKeys(enabled = true) { return useIndex("keys", listKeys, enabled); }
export function useTemplates(enabled = true) { return useIndex("templates", listTemplates, enabled); }
export function useActivity(template?: string, key?: string) {
  return useIndex("activity", (offset, signal) => listActivity(offset, signal, template, key), true, template, key);
}
export function useTemplate(id: string, version?: number) {
  const root = useAccessKey();
  return useQuery({
    queryKey: [...root, "template", id, version], queryFn: ({ signal }) => readTemplate(id, version, signal),
    enabled: !!root[1] && !!id, retry: false, gcTime: 0,
  });
}
function useAccessChange<T, Response>(fn: (value: T) => Promise<Response>) {
  const root = useAccessKey();
  const client = useQueryClient();
  return useMutation({
    mutationFn: fn, retry: false, gcTime: 0,
    onSuccess: () => { void client.invalidateQueries({ queryKey: root }); },
  });
}
export function useIssueKey(reveal: (key: IssuedKey) => void) {
  const root = useAccessKey();
  const client = useQueryClient();
  return useMutation({
    retry: false, networkMode: "always", gcTime: 0,
    mutationFn: async (value: KeyOptions | string) => {
      const key = await issueKey(value);
      if (useAuthStore.getState().user?.id === root[1]) reveal(key);
    },
    onSuccess: () => { void client.invalidateQueries({ queryKey: root }); },
  });
}
export function useRevokeKey() { return useAccessChange(revokeKey); }
export function useChangeTemplate() { return useAccessChange(changeTemplate); }
