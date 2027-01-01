import { useQuery } from "@tanstack/react-query";
import { useAuthStore } from "../auth/stores/authStore";
import { host } from "../../shared/host";
import { listTools, type ToolDefinition } from "../../shared/services/DesktopBridge";

export const catalogKey = (account: string) => ["local-tools", account] as const;
export function useCatalog(enabled = true) {
  const account = useAuthStore(state => state.user?.id ?? "");
  return useQuery({
    queryKey: catalogKey(account), enabled: !!account && enabled && host.acceptsMethod("tools:list"),
    queryFn: ({ signal }) => listTools(signal), retry: false, staleTime: 30_000, gcTime: 60_000
  });
}

export function toolLabel(name: string) {
  switch (name) {
    case "web_search": return "Search the web";
    case "read_page": return "Read a web page";
    case "run_javascript": return "Run JavaScript";
    default: return name;
  }
}

// JSON Schema property order can change across storage and native serialization.
function ordered(value: unknown): unknown {
  if (Array.isArray(value)) return value.map(ordered);
  if (!value || typeof value !== "object") return value;
  return Object.fromEntries(Object.entries(value).sort(([a],[b]) => a < b ? -1 : a > b ? 1 : 0)
    .map(([key, item]) => [key, ordered(item)]));
}
export function matchesDefinition(left: ToolDefinition, right: ToolDefinition) {
  return left.function.name === right.function.name && JSON.stringify(ordered(left)) === JSON.stringify(ordered(right));
}
