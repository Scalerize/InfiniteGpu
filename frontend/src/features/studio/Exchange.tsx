import { Message } from "../../shared/components/Message";
import { formatDuration } from "../../shared/utils/taskDisplay";
import { ProgressBar } from "../../shared/components/ProgressBar";
import { useEffect, useRef, useState } from "react";
import { useQuery, useMutation, useQueryClient } from "@tanstack/react-query";
import { ClipboardList, Loader2, RotateCcw, Square, Pencil } from "lucide-react";
import { apiRequest } from "../../shared/utils/apiClient";
import type { TemplateDefinition } from "../access/contracts";
import { iconAction, shortDate, utc } from "../access/presentation";
import { hintStyle } from "../requestor/components/request/formStyles";
import { requestKeys } from "../requestor/queries/pages";
import { activityPercent, type TaskActivity } from "../requestor/taskActivity";
import { invalidateMyTasksQueryKey } from "../requestor/queries/useMyTasksQuery";
import { Output, Preview, TextActions } from "./Output";
import { compatible, validateFile } from "./files";
import { finished, fresh, restoreInput, path, post, type Draft, type Media, type Result, type Turn } from "./api";
import { useStudioTask } from "./useStudioTask";
import { ToolActivity } from "../tools/ToolActivity";
import { useToolActivity } from "../tools/exchange";

const priceFormat = new Intl.NumberFormat("en-US", { maximumFractionDigits: 12 });

function Elapsed({ start }: { start: string }) {
  const [seconds, set] = useState(0);
  useEffect(() => {
    const tick = () => set(Math.max(0, Math.floor((Date.now() - utc(start).getTime()) / 1000)));
    tick();
    const timer = setInterval(tick, 1000);
    return () => clearInterval(timer);
  }, [start]);
  return <span className="text-xs tabular-nums">{seconds}s</span>;
}

export function Exchange({
  position,
  account,
  id,
  thread,
  model,
  turn,
  reuse,
  onViewTask,
}: {
  position: number;
  account: string;
  id: string;
  thread: string;
  model: TemplateDefinition;
  turn: Turn;
  reuse?: (draft: Draft) => void;
  onViewTask: () => void;
}) {
  const cache = useQueryClient();
  const base = path(id, thread);
  const url = base + "/turns/" + turn.taskId;
  const tracking = useToolActivity(entries => !!entries[account+"/"+turn.requestId]?.stop);
  const key = ["studio-result", account, turn.taskId];
  const refresh = () => {
    void cache.invalidateQueries({ queryKey: ["studios", account, id] });
    void cache.invalidateQueries({ queryKey: invalidateMyTasksQueryKey });
    void cache.invalidateQueries({ queryKey: ["financeSummary", account] });
  };
  const result = useQuery({
    queryKey: key,
    queryFn: async ({ signal }) => {
      const data = await apiRequest<Result>(url, { signal });
      if (data.terminal && !finished(turn.status)) refresh();
      return data;
    },
    refetchInterval: (q) => (tracking || q.state.data?.terminal ? false : 2000),
    staleTime: 60000,
  });
  const stop = useMutation({
    mutationFn: () => post(url + "/cancel", {}),
    onSuccess: () => { refresh(); return cache.invalidateQueries({ queryKey: key }); },
  });
  const retryId = useRef<string | null>(null);
  const regenerate = useMutation({
    mutationFn: async () => {
      const request = {
        requestId: (retryId.current ??= crypto.randomUUID()),
        inputs: turn.inputs,
        ...(model.toolPolicy && {enabledTools:[]}),
        position: (await apiRequest<{ turns: Turn[] }>(base)).turns.length,
      };
      const quote = await post<{ quoteId: string }>(base + "/quote", request);
      return post(base + "/turns", { ...request, quoteId: quote.quoteId });
    },
    onSuccess: () => {
      retryId.current = null;
    },
    onSettled: refresh,
    retry: false,
  });
  const [fileError, setError] = useState("");
  async function attach(file: Media) {
    try {
      const field = model.inputs.find((f) => compatible(f, file.format));
      if (!field) return;
      const response = await fetch(file.url, { credentials: "omit", referrerPolicy: "no-referrer" });
      if (!response.ok) throw new Error("Cannot download this result.");
      const input = new File([await response.blob()], file.name + "." + file.format);
      await validateFile(field, input);
      reuse?.({ ...fresh(), files: { [field.name]: input } });
    } catch (e) {
      setError((e as Error).message);
    }
  }
  const live = useQuery<TaskActivity>({ queryKey: requestKeys.progress(account, turn.taskId), enabled: false }).data;
  const data = result.data;
  const terminal = data?.terminal || finished(turn.status);
  const failed = (data?.terminal ? data.status : turn.status) === "Failed";
  const resultError = failed || data?.terminal ? null : result.error;
  const { data: task } = useStudioTask(account, turn.taskId, data?.status === "Completed");
  const duration = task?.status === "Completed" ? task.durationSeconds : undefined;
  const charge = Number(data?.chargedUsd);
  const price = data?.chargedUsd && (charge ? model.toolPolicy ? "$" + priceFormat.format(charge) : priceFormat.format(charge) + "$" : "No charge");
  const tokens = data?.usage?.outputTokens;
  const outputs = data?.items.flatMap((item) => Object.entries(item.outputs)) ?? [];
  const text = outputs.length === 1 && typeof outputs[0][1] === "string" ? outputs[0][1] : undefined;
  const progress = activityPercent(live);
  const image = turn.files.find((f) => model.inputs.some((i) => i.kind === "image" && i.name === f.name))?.url;
  const error = stop.error || regenerate.error || resultError;
  return (
    <article className="space-y-2.5">
      <div className="group ml-auto w-fit max-w-[88%]">
        <div className="space-y-2 rounded-2xl rounded-br-md bg-indigo-50 px-4 py-2.5 text-[15px] leading-6 dark:bg-indigo-950">
          {turn.files.map((file) => (
            <Preview key={file.name} {...file} />
          ))}
          {Object.entries(turn.inputs)
            .filter(([name]) => !turn.files.some((f) => f.name === name))
            .map(([name, value]) => (
              <div key={name} className="max-h-60 overflow-auto whitespace-pre-wrap [overflow-wrap:anywhere]">
                {!["prompt", "text", "question"].includes(name) && <span className={hintStyle}>{name} · </span>}
                {typeof value === "string" ? (
                  value
                ) : (
                  <details>
                    <summary>View input</summary>
                    {JSON.stringify(value)}
                  </details>
                )}
              </div>
            ))}
          {!Object.keys(turn.inputs).length && "Generate"}
        </div>
        <div className={hintStyle + " mt-1 flex items-center justify-end gap-1"}>
          {shortDate(turn.createdAt)}
          {reuse && (
            <button
              aria-label="Edit and resend"
              className="rounded-md p-1 text-slate-500 hover:bg-slate-100 hover:text-indigo-600 dark:text-slate-400 dark:hover:bg-slate-800"
              onClick={() => reuse(restoreInput(turn, fresh()))}
            >
              <Pencil size={13} />
            </button>
          )}
        </div>
      </div>
      {turn.contextTrimmed && <p className={hintStyle}>Only recent exchanges fit in this model’s context.</p>}
      {data?.items.flatMap((item) =>
        Object.entries(item.outputs).map(([name, value]) => (
          <Output
            canCopy={data.terminal}
            separateActions={text !== undefined}
            fileOutput={model.outputs.some((f) => f.name === name && ["binary", "image", "audio"].includes(f.kind))}
            key={name}
            value={value}
            name={name}
            image={image}
            pipeline={model.pipeline}
            onUseFile={
              reuse && model.inputs.some((f) => compatible(f, (value as Media)?.format ?? "")) ? attach : undefined
            }
          />
        )),
      )}
      {failed && (
        <Message variant="warning" compact announce={false}>
          This task stopped without a result. Open the task for details.
        </Message>
      )}
      {model.toolPolicy && <ToolActivity account={account} studio={id} thread={thread} turn={turn} position={position}
        model={model} pending={!!data?.toolCalls?.length && !!reuse} stop={() => stop.mutate()} />}
      {data?.toolError && <Message variant="warning" compact>{data.toolError}</Message>}
      {!terminal && !model.toolPolicy && live?.language?.text && <p className="whitespace-pre-wrap">{live.language.text}</p>}
      {!terminal && !resultError && progress != null && (
        <ProgressBar
          label="Task progress"
          className="h-1.5 w-full"
          value={progress}
        />
      )}
      {!terminal && !tracking && !resultError && (
        <div role="status" aria-label={data?.status === "InProgress" ? "In progress" : undefined} className="flex items-center gap-2 text-sm">
          <Loader2 size={16} className="animate-spin" />
          {data?.status === "Pending"
            ? "Waiting for a device…"
            : data?.status === "InProgress"
              ? null
              : (data?.status ?? "Loading…")}
          <Elapsed start={turn.createdAt} />
          <button type="button" className={iconAction} title="Cancel" aria-label="Cancel" disabled={stop.isPending} onClick={() => stop.mutate()}>
            <Square size={13} aria-hidden />
          </button>
        </div>
      )}
      {(error || fileError) && (
        <Message variant="danger" compact>
          {error?.message || fileError}
        </Message>
      )}
      <div className={hintStyle + " flex flex-wrap items-center gap-0.5 -ml-2"}>
        {data?.terminal && text !== undefined && <TextActions text={text} name={outputs[0][0]} />}
        {terminal && reuse && !tracking && !data?.toolCalls?.length && (
          <button type="button" className={iconAction} title={model.toolPolicy ? "Review and resend" : "Regenerate"}
            aria-label={model.toolPolicy ? "Review and resend" : "Regenerate"}
            disabled={regenerate.isPending} onClick={() => model.toolPolicy ? reuse(restoreInput(turn, fresh())) : regenerate.mutate()}>
            <RotateCcw size={14} aria-hidden />
          </button>
        )}
        {(terminal || resultError) && (
          <button type="button" className={iconAction} title="View task" aria-label="View task" onClick={onViewTask}>
            <ClipboardList size={14} aria-hidden />
          </button>
        )}
        {(turn.stepCount ?? 0) > 1 && <span className="ml-1 tabular-nums">{turn.stepCount} inferences · {turn.totalUsd ? "$"+priceFormat.format(turn.totalUsd)+" total" : "No charge"}</span>}
        {(duration != null || (price && !(turn.stepCount && turn.stepCount > 1)) || !!tokens) && (
          <span className="ml-1 inline-flex items-baseline gap-1 whitespace-nowrap tabular-nums">
            {duration != null && (
              <span title="Generation time">
                <span className="sr-only">Generation time </span>{formatDuration(duration)}
              </span>
            )}
            {price && !(turn.stepCount && turn.stepCount > 1) && (
              <>
                {duration != null && <span aria-hidden>·</span>}
                <span>{price}</span>
              </>
            )}
            {tokens ? (
              <>
                {(duration != null || price) && <span aria-hidden>·</span>}
                <span>{tokens} tokens</span>
              </>
            ) : null}
          </span>
        )}
      </div>
    </article>
  );
}
