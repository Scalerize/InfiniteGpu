import { useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { Check, ChevronDown, ShieldCheck, Square } from "lucide-react";
import { host } from "../../shared/host";
import { hintStyle, labelStyle, primaryButton, secondaryButton, textButton } from "../requestor/components/request/formStyles";
import type { TemplateDefinition } from "../access/contracts";
import type { Turn } from "../studio/api";
import { followExchange, resumable, useToolActivity } from "./exchange";
import { toolLabel } from "./catalog";

function argumentsPreview(name: string, value: string) {
  try {
    const args = JSON.parse(value);
    if (name === "run_javascript" && typeof args.code === "string" && Object.keys(args).length === 1) return args.code;
    if (name === "read_page" && typeof args.url === "string" && Object.keys(args).length === 1) return args.url;
    return JSON.stringify(args, null, 2);
  } catch { return value; }
}

export function ToolActivity({ account, studio, thread, turn, model, position, pending, stop }: {
  account: string; studio: string; thread: string; turn: Turn; model: TemplateDefinition;
  position: number; pending: boolean; stop: () => void;
}) {
  const state = useToolActivity(entries => entries[account + "/" + turn.requestId]);
  const [expanded, setExpanded] = useState(false);
  const review = state?.review;
  const cache = useQueryClient();
  if (!model.toolPolicy) return null;
  const waiting = pending && !turn.stopped && !state?.stop;
  if (!waiting && !turn.stopped && !state?.status && !state?.events.length && !state?.error && !state?.stop) return null;
  const sources = expanded ? new Map(state?.events.flatMap(event => event.sources.map(source =>
    [source.url, source.title] as const))) : undefined;
  return <section aria-label="Tool activity" className="space-y-2 border-l-2 border-indigo-300 pl-3 text-sm dark:border-indigo-600">
    {turn.stopped && <p className={hintStyle}>Stopped on your device.</p>}
    {!!state?.events.length && <div>
      <button type="button" aria-expanded={expanded} className={textButton + " flex max-w-full items-center gap-1"}
        onClick={() => setExpanded(!expanded)}>
        <Check size={15} aria-hidden />Recent tools
        <ChevronDown size={14} className={expanded ? "rotate-180" : ""} aria-hidden />
      </button>
      {expanded && <ol>{state.events.map((event,index) => <li key={index} className={hintStyle+" py-1 [overflow-wrap:anywhere]"}>
        {toolLabel(event.name)} · {event.detail} · {event.duration} ms
      </li>)}</ol>}
      {!!sources?.size && <ul aria-label="Sources" className="mt-1 text-xs [overflow-wrap:anywhere]">
        {Array.from(sources, ([url, title]) => <li key={url}>
          <a href={url} target="_blank" rel="noopener noreferrer"
            className="inline-block py-1.5 text-indigo-700 underline underline-offset-2 dark:text-indigo-300">{title}</a>
        </li>)}
      </ul>}
    </div>}
    {state?.status && !review && <p role="status" className={hintStyle}>{state.status}</p>}
    {state?.repeating && <p role="status" className={hintStyle}>The model requested the same action again. You can stop this response.</p>}
    {review && <div className="space-y-3">
      <h4 aria-live="polite" className={labelStyle+" flex items-center gap-1.5 [overflow-wrap:anywhere]"}>
        <ShieldCheck aria-hidden size={17} className="shrink-0 text-indigo-600 dark:text-indigo-300" />
        {review.server ? "Allow "+toolLabel(review.call.function.name)+"?" : toolLabel(review.call.function.name)+"?"}
      </h4>
      <p className={hintStyle}>{review.server ? "The following data will be sent to "+review.server+"." :
        review.call.function.name === "run_javascript" ? "Code runs in isolation on "+host.currentDeviceInline+"." :
        "This device will connect to the requested website."} The result will be shared with the model.</p>
      <pre className="max-h-44 overflow-auto rounded-lg bg-slate-100 p-3 font-mono text-xs whitespace-pre-wrap [overflow-wrap:anywhere] dark:bg-slate-900">
        {argumentsPreview(review.call.function.name,review.call.function.arguments)}
      </pre>
      <div className="flex flex-wrap gap-2">
        <button type="button" className={secondaryButton} onClick={() => review.decide(false)}>Decline</button>
        <button type="button" className={primaryButton} onClick={() => review.decide(true)}>Allow once</button>
      </div>
    </div>}
    {waiting && <p className={hintStyle}>Waiting for the device that sent this message. No action will run from history.</p>}
    {state?.error && <p className="text-sm text-rose-700 dark:text-rose-300" role="alert">{state.error}</p>}
    <div className="flex flex-wrap gap-3">
      {waiting && resumable(account,turn.requestId) && <button type="button" className={secondaryButton}
        onClick={() => followExchange({account,studio,thread,cache,task:turn.taskId, definitions:model.toolPolicy!.tools,
          request:{ requestId:turn.requestId, position, inputs:turn.inputs, enabledTools:model.toolPolicy!.tools.map(t=>t.function.name) }},true)}>
        Resume on this device</button>}
      {state?.resume && <button type="button" className={secondaryButton} onClick={state.resume}>Continue</button>}
      {(state?.stop || waiting) && <button type="button" className={textButton + " inline-flex min-h-9 items-center gap-1.5 max-sm:min-h-11"} onClick={state?.stop ?? stop}>
        <Square size={11} fill="currentColor" aria-hidden /> Stop response
      </button>}
    </div>
  </section>;
}
