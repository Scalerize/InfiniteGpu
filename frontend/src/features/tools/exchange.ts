import { create } from "zustand";
import type { QueryClient } from "@tanstack/react-query";
import { useAuthStore } from "../auth/stores/authStore";
import { invalidateMyTasksQueryKey } from "../requestor/queries/useMyTasksQuery";
import { apiRequest } from "../../shared/utils/apiClient";
import { listTools, runTool, type LocalTool, type ToolCall, type ToolDefinition } from "../../shared/services/DesktopBridge";
import { path, type Inputs, type Result } from "../studio/api";
import { matchesDefinition, toolLabel } from "./catalog";

type TurnRequest = { requestId: string; position: number; inputs: Inputs; enabledTools?: string[] };
type Ticket = { taskId?: string; quoteId?: string };
type Reply = { tool_call_id: string; content: string };
type Source = { url: string; title: string };
type Activity = {
  status?: string; error?: string; repeating?: boolean; review?: { call: ToolCall; server?: string; decide: (allow: boolean) => void };
  stop?: () => void; resume?: () => void; events: { name: string; detail: string; duration: number; sources: Source[] }[];
};
type Exchange = { account: string; studio: string; thread: string; request: TurnRequest; task: string;
  definitions: ToolDefinition[]; cache: QueryClient };
export const useToolActivity = create<Record<string, Activity>>(() => ({}));
const scope = (item: Exchange) => item.account + "/" + item.request.requestId;
const active = new Map<string,AbortController>();
const marker = (id: string) => "ig.pending-tool." + id;

useAuthStore.subscribe((now, before) => {
  if (now.user?.id === before.user?.id) return;
  for (const controller of active.values()) controller.abort();
  active.clear();
  useToolActivity.setState({}, true);
});

const sleep = (signal: AbortSignal) => new Promise<void>((resolve, reject) => {
  signal.throwIfAborted();
  const close = () => { window.clearTimeout(timer); reject(signal.reason); };
  const timer = window.setTimeout(() => { signal.removeEventListener("abort", close); resolve(); }, 1200);
  signal.addEventListener("abort", close, { once: true });
});

function webSources(name: string, content: string): Source[] {
  if (name !== "web_search" && name !== "read_page") return [];
  try {
    const data = JSON.parse(content);
    const sources: Source[] = [];
    for (const item of (Array.isArray(data) ? data : [data]).slice(0, 5)) {
      if (typeof item?.url !== "string" || item.url.length > 2048 || !item.url.startsWith("https://")) continue;
      const url = new URL(item.url);
      if (url.username || url.password) continue;
      const label = typeof item.title === "string" ? item.title.trim().slice(0, 120) : "";
      sources.push({ url: url.href, title: label ? url.hostname + " · " + label : url.hostname });
    }
    return sources;
  } catch { return []; }
}

async function currentTool(definition: ToolDefinition, signal: AbortSignal) {
  const catalog = await listTools(signal);
  const local = catalog.tools.find(t => matchesDefinition(t.definition, definition));
  if (!local || local.unavailable) throw new Error("Check this tool and its permissions in Settings.");
  return { local, server: catalog.servers.find(s => s.id === local.serverId)?.name };
}

function requireApproval(tool: LocalTool) {
  return tool.sensitive || !!tool.serverId || tool.definition.function.name !== "web_search";
}

// Starts only on a user send or an explicit local resume. A GET, remount, status
// notification or background refresh can never start an action.
export function followExchange(exchange: Exchange, resuming = false) {
  const { request, definitions, cache, studio, account, thread } = exchange;
  const key = scope(exchange);
  if (active.has(key) || !request.enabledTools?.length || useAuthStore.getState().user?.id !== account) return;
  const controller = new AbortController();
  const signal = controller.signal;
  const base = path(studio, thread);
  let task = exchange.task;
  let previous: string | undefined;
  let answers: Reply[] = [];
  let inFlight: string | undefined;
  let lastAction: ToolCall["function"] | undefined;
  let stopping = false;
  const update = (patch: Partial<Activity>) => {
    if (active.get(key) !== controller) return;
    useToolActivity.setState(state => ({ [key]: { ...(state[key] ?? { events: [] }), ...patch } }));
  };
  const refresh = () => {
    void cache.invalidateQueries({ queryKey: ["studios", account, studio] });
    void cache.invalidateQueries({ queryKey: invalidateMyTasksQueryKey });
    void cache.invalidateQueries({ queryKey: ["financeSummary", account] });
  };
  const mark = () => {
    // Only the grant names and opaque IDs survive a restart, never arguments or results.
    localStorage.setItem(marker(key), JSON.stringify({ enabledTools: request.enabledTools, inFlight }));
  };
  const clear = () => {
    try { localStorage.removeItem(marker(key)); } catch { /* Native receipts still protect completed actions. */ }
    update({ status: undefined, review: undefined, stop: undefined, resume: undefined, repeating:false });
    if (active.get(key) === controller) active.delete(key);
    refresh();
    // Bound the number of retained summaries independent of the number of exchanges.
    const all = useToolActivity.getState();
    const expired = Object.keys(all).filter(id => !active.has(id)).slice(0,-16);
    if (expired.length) useToolActivity.setState(Object.fromEntries(Object.entries(all).filter(([id]) => !expired.includes(id))),true);
  };
  const stop = async () => {
    if (stopping) return;
    stopping = true;
    controller.abort();
    update({status:"Stopping…", review:undefined, resume:undefined});
    try {
      await apiRequest(base+"/turns/"+task+"/cancel", { method:"POST", body:{} });
    } catch { update({ error:"Check the latest task. It may have finished before the stop request." }); }
    finally { clear(); }
  };
  const approve = (call: ToolCall, server?: string) => new Promise<boolean>((resolve, reject) => {
    const cancel = () => reject(signal.reason);
    signal.throwIfAborted();
    signal.addEventListener("abort",cancel,{once:true});
    const decide = (allow: boolean) => {
      signal.removeEventListener("abort",cancel);
      update({review:undefined});
      resolve(allow);
    };
    update({ status:"Permission needed", review:{ call, server, decide } });
  });

  async function advance() {
    update({resume:undefined,error:undefined});
    try {
      while (true) {
        signal.throwIfAborted();
        if (document.hidden) {
          update({status:"Waiting for this app…"});
          await sleep(signal);
          continue;
        }
        update({status:"Waiting for the model…"});
        const result = await apiRequest<Result>(base+"/turns/"+task, {signal});
        signal.throwIfAborted();
        if (!result.terminal) { await sleep(signal); continue; }
        cache.setQueryData(["studio-result",account,task], result);
        if (!result.toolCalls?.length || result.toolError || result.status !== "Completed") { clear(); return; }
        if (document.hidden) continue;
        if (previous !== task) { previous = task; answers = []; }
        for (const call of result.toolCalls) {
          if (answers.some(answer => answer.tool_call_id === call.id)) continue;
          const name = call.function.name;
          const definition = definitions.find(d => d.function.name === name);
          if (!request.enabledTools?.includes(name) || !definition) throw new Error("The requested tool was not selected.");
          const {local,server} = await currentTool(definition,signal);
          update({ repeating:lastAction?.name === name && lastAction.arguments === call.function.arguments });
          const review = requireApproval(local);
          const allowed = !review || await approve(call,server);
          signal.throwIfAborted();
          if (document.hidden) throw new Error("Return to Studio to review this request.");
          let content = "The user declined this action.";
          let detail = "Declined";
          const start = performance.now();
          if (allowed) {
            // Permission may have been open while the turn was stopped or the
            // template replaced. Never run a stale action after an approval.
            if (review || answers.length) {
              const latest = await apiRequest<Result>(base+"/turns/"+task, {signal});
              if (!latest.terminal || latest.status !== "Completed" || latest.toolError ||
                !latest.toolCalls?.some(c => c.id === call.id && c.function.name === name &&
                  c.function.arguments === call.function.arguments)) { clear(); return; }
              signal.throwIfAborted();
              if (document.hidden) throw new Error("Return to Studio to review this request.");
            }
            inFlight = call.id;
            mark();
            update({status:toolLabel(name)+"…"});
            const outcome = await runTool({exchangeId: request.requestId, call, schemaId: local.schemaId, approved:true},signal);
            signal.throwIfAborted();
            if (outcome.uncertain || outcome.toolCallId !== call.id) throw new Error("The last action could not be verified. Check it before starting again.");
            content = outcome.error || outcome.content;
            detail = outcome.error || "Completed";
          }
          answers.push({tool_call_id:call.id, content});
          lastAction = call.function;
          // After a restart a pending result may already have side effects. Keep
          // this marker until its acceptance, even for an interrupted batch.
          const events = useToolActivity.getState()[key].events;
          update({events:[...events.slice(-15), {name,detail,duration:Math.round(performance.now()-start),
            sources:webSources(name,content)}]});
        }
        signal.throwIfAborted();
        if (document.hidden) continue;
        update({status:"Checking the next inference…"});
        const body = {...request, toolResponse:{taskId:task,results:answers}};
        const quote = await apiRequest<Ticket>(base+"/quote", {method:"POST",body,signal});
        signal.throwIfAborted();
        if (!quote.taskId && !quote.quoteId) throw new Error("Could not verify the next inference price.");
        const ticket = quote.taskId ? quote : await apiRequest<Ticket>(base+"/turns", {method:"POST", body:{...body,quoteId:quote.quoteId}, signal});
        if (!ticket.taskId || ticket.taskId === task) throw new Error("Could not confirm the next inference.");
        task = ticket.taskId;
        inFlight = undefined;
        mark();
        refresh();
      }
    } catch (reason) {
      if (signal.aborted) return;
      const uncertain = inFlight && !answers.some(answer => answer.tool_call_id === inFlight);
      update({status:undefined,review:undefined,
        error:uncertain ? "The last action may have run. It will not be repeated." :
          reason instanceof Error ? reason.message : "The connection was interrupted.",
        resume:uncertain ? undefined : () => {
          if (useToolActivity.getState()[key]?.resume) void advance();
        }});
    }
  }

  if (resuming) {
    const saved = readGrant(key);
    if (!saved || saved.inFlight) return;
    request.enabledTools = saved.enabledTools;
  }
  active.set(key, controller);
  update({stop:() => void stop()});
  try { mark(); } catch { update({error:"Device storage is unavailable. Stop this response."}); return; }
  void advance();
}

function readGrant(key: string) {
  try {
    const value = JSON.parse(localStorage.getItem(marker(key)) ?? "null");
    if (Array.isArray(value?.enabledTools) && value.enabledTools.length && value.enabledTools.every((s:unknown) => typeof s === "string"))
      return value as { enabledTools: string[]; inFlight?: string };
  } catch { return; }
}

export function resumable(account: string, requestId: string) {
  const saved = readGrant(account+"/"+requestId);
  return !!saved && !saved.inFlight;
}
