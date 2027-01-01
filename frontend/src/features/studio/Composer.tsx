import { Message } from "../../shared/components/Message";
import { useEffect, useRef, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { ArrowUp, Mic, Paperclip, Square, X } from "lucide-react";
import { putFile } from "../requestor/dispatchRequest";
import { extension } from "../requestor/requestValidation";
import { invalidateMyTasksQueryKey } from "../requestor/queries/useMyTasksQuery";
import { hintStyle, inputStyle, primaryButton } from "../requestor/components/request/formStyles";
import type { ModelField, TemplateDefinition } from "../access/contracts";
import { fieldDescription, iconAction } from "../access/presentation";
import { compatible, documentPage, formats, recordWav, validateFile } from "./files";
import { fresh, welcome, keepsSource, path, post, finished, type Draft, type Inputs, type Turn } from "./api";
import { Preview } from "./Output";
import { ToolPicker } from "../tools/ToolPicker";
import { followExchange, useToolActivity } from "../tools/exchange";

type Props = {
  account: string;
  id: string;
  thread?: string;
  model: TemplateDefinition;
  turns: Turn[];
  draft: Draft;
  busy: boolean;
  change: (next: Draft) => void;
  onSent: (conversation: string, next: Draft) => void;
};
type Ticket = { taskId?: string; quoteId?: string };

function LocalPreview({ file, imageIcon }: { file: File; imageIcon?: boolean }) {
  const [url, set] = useState("");
  useEffect(() => {
    const value = URL.createObjectURL(file);
    set(value);
    return () => URL.revokeObjectURL(value);
  }, [file]);
  return url ? <Preview url={url} format={extension(file)} imageIcon={imageIcon} /> : null;
}

function inline(field: ModelField, text: string) {
  if (field.kind === "text") return text;
  if (field.name === "labels" && !text.trim().startsWith("["))
    return text
      .split(",")
      .map((label) => label.trim())
      .filter(Boolean);
  try {
    return JSON.parse(text);
  } catch {
    throw new Error("Enter valid JSON for " + field.name + ".");
  }
}

function Grid({ text, onChange }: { text: string; onChange: (text: string) => void }) {
  let rows: unknown;
  try {
    rows = JSON.parse(text);
  } catch {
    return null;
  }
  if (
    !Array.isArray(rows) ||
    !rows.length ||
    rows.length > 100 ||
    !rows.every(
      (row) =>
        Array.isArray(row) &&
        row.length <= 20 &&
        row.every((cell) => typeof cell === "number" || typeof cell === "string"),
    )
  )
    return null;
  const data = rows as (number | string)[][];
  return (
    <div className="max-h-44 overflow-auto">
      <table>
        <tbody>
          {data.map((row, i) => (
            <tr key={i}>
              {row.map((cell, j) => (
                <td key={j}>
                  <input
                    className="w-24 rounded border border-slate-300 p-1 text-xs dark:border-slate-600"
                    aria-label={"Row " + (i + 1) + " column " + (j + 1)}
                    value={cell}
                    onChange={(e) => {
                      const next = e.target.value;
                      data[i][j] = next.trim() && Number.isFinite(+next) ? +next : next;
                      onChange(JSON.stringify(data));
                    }}
                  />
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

export function Composer({ account, id, thread, model, turns, draft, busy, change, onSent }: Props) {
  const cache = useQueryClient();
  const [error, fail] = useState("");
  const [stage, setStage] = useState("");
  const [recording, record] = useState(false);
  const microphone = useRef<Awaited<ReturnType<typeof recordWav>> | null>(null);
  useEffect(
    () => () => {
      microphone.current?.stop();
    },
    [],
  );
  const pending = useRef(false);
  const inputRef = useRef<HTMLTextAreaElement>(null);
  useEffect(() => {
    if (!stage && !recording && window.matchMedia("(pointer:fine)").matches) {
      inputRef.current?.focus({ preventScroll: true });
    }
  }, [stage, recording]);
  const created = useRef(thread);
  const pdfPage = useRef(1);
  const [page, setPage] = useState(1);
  const [pdf, setPdf] = useState<File>();
  const fields = model.inputs.filter((f) => f.fixed == null);
  const binary = fields.filter((f) => !["json", "text"].includes(f.kind));
  const documentModel = model.pipeline === "document-question-answering";
  const source = keepsSource(model.pipeline);
  const last = turns.at(-1);
  const following = useToolActivity(entries => !!last && !!entries[account+"/"+last.requestId]?.stop);
  const reviewing = useToolActivity(entries => !!last && !!entries[account+"/"+last.requestId]?.review);
  const enabled = model.toolPolicy?.tools.filter(tool => draft.enabledTools?.includes(tool.function.name)) ?? [];
  const missingMessage = !!model.toolPolicy && !draft.values.prompt?.trim() &&
    (enabled.length > 0 || !model.inputs.some(field => field.name === "prompt" && field.optional) ||
      !model.inputs.some(field => !["text", "json"].includes(field.kind) &&
        (field.fixed != null || draft.files[field.name] || draft.refs[field.name])));
  const waiting =
    (!!model.toolPolicy || model.source === "language" || model.pipeline === "text-generation") &&
    (busy || following || turns.some((t) => !finished(t.status) && !t.stopped));
  const edit = (patch: Partial<Draft>) => {
    fail("");
    change({ ...draft, ...patch, requestId: crypto.randomUUID() });
  };
  const value = (name: string, text: string) => edit({ values: { ...draft.values, [name]: text } });
  const remove = (name: string) => {
    const files = { ...draft.files },
      refs = { ...draft.refs };
    delete files[name];
    delete refs[name];
    const values = { ...draft.values };
    if (documentModel) {
      setPdf(undefined);
      delete values.word_boxes;
    }
    edit({ files, refs, values, previews: draft.previews.filter((f) => f.name !== name) });
  };
  async function attach(file: File, field?: ModelField, number = page) {
    fail("");
    try {
      if (documentModel && extension(file) === "pdf") {
        setStage("Reading page…");
        const { image, boxes } = await documentPage(file, number);
        const imageField = binary.find((f) => f.kind === "image");
        const files = { ...draft.files };
        if (imageField) {
          await validateFile(imageField, image);
          files[imageField.name] = image;
        }
        setPdf(file);
        pdfPage.current = number;
        edit({
          files,
          refs: {},
          previews: [],
          values: { ...draft.values, word_boxes: boxes.length ? JSON.stringify(boxes) : "" },
        });
        if (!boxes.length) fail("This page has no selectable text. Add OCR word boxes below.");
        return;
      }
      const target = field ?? binary.find((f) => compatible(f, extension(file)));
      if (!target) throw new Error("Choose a supported file for this model.");
      await validateFile(target, file);
      const refs = { ...draft.refs };
      delete refs[target.name];
      const values = { ...draft.values };
      if (documentModel) delete values.word_boxes;
      setPdf(undefined);
      edit({
        values,
        files: { ...draft.files, [target.name]: file },
        refs,
        previews: draft.previews.filter((f) => f.name !== target.name),
      });
    } catch (e) {
      fail((e as Error).message);
    } finally {
      setStage("");
    }
  }
  async function importData(file: File, name: string) {
    try {
      const data = await file.text();
      if (extension(file) === "csv") {
        const csv = await import("papaparse");
        const rows = csv.parse(data, { dynamicTyping: true, skipEmptyLines: true });
        if (rows.errors.length) throw new Error(rows.errors[0].message);
        value(name, JSON.stringify(rows.data));
      } else value(name, JSON.stringify(JSON.parse(data)));
    } catch {
      fail("Choose a valid CSV or JSON file.");
    }
  }
  async function mic(field: ModelField) {
    if (microphone.current) {
      microphone.current.stop();
      return;
    }
    let stream: MediaStream | undefined;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      const capture = (microphone.current = await recordWav(stream));
      record(true);
      await attach(await capture.result, field);
    } catch {
      fail("Microphone unavailable. Upload an audio file instead.");
    } finally {
      stream?.getTracks().forEach((t) => t.stop());
      microphone.current = null;
      record(false);
    }
  }
  async function send() {
    if (pending.current || stage || recording || waiting || missingMessage) return;
    pending.current = true;
    fail("");
    const inputs: Inputs = Object.assign(Object.create(null), draft.refs);
    try {
      for (const field of fields) {
        const name = field.name;
        const text = draft.values[name];
        if (["text", "json"].includes(field.kind) && text?.trim()) inputs[name] = inline(field, text);
        if (!field.optional && inputs[name] == null && !draft.files[name])
          throw new Error("Add " + name.replaceAll("_", " ") + " before sending.");
        if (field.maxBytes && text && new TextEncoder().encode(text).length > field.maxBytes)
          throw new Error(name + " is too long.");
      }
      if (pdf && page !== pdfPage.current) throw new Error("Wait for the selected page to load before sending.");
      const refs = { ...draft.refs };
      const target = model.target === "Personal" ? "personal" : model.target === "Mixed" ? "mixed" : "network";
      for (const field of binary) {
        const file = draft.files[field.name];
        if (!file || refs[field.name]) continue;
        setStage("Uploading " + file.name + "…");
        await validateFile(field, file);
        refs[field.name] = await putFile(
          target,
          file,
          {
            taskId: id,
            subtaskId: crypto.randomUUID(),
            fileType: 1,
            inputName: field.name,
            fileExtension: extension(file),
          },
          new AbortController().signal,
        );
        change({ ...draft, refs: { ...refs } });
      }
      Object.assign(inputs, refs);
      setStage("Preparing request…");
      if (!created.current) {
        const title = (
          Object.values(draft.values).find((v) => v && !v.startsWith("[")) ||
          Object.values(draft.files)[0]?.name ||
          "New project"
        )
          .replace(/\s+/g, " ")
          .trim()
          .slice(0, 75);
        created.current = (await post(path(id) + "/conversations", { title })).id;
      }
      const conversation = created.current;
      const base = path(id, conversation);
      const request = { requestId: draft.requestId, position: turns.length, inputs,
        ...(model.toolPolicy && {enabledTools:enabled.map(t => t.function.name)}) };
      const quote = await post<Ticket>(base + "/quote", request);
      let ticket = quote;
      if (!quote.taskId) {
        if (!quote.quoteId) throw new Error("Unable to validate this request. Try again.");
        setStage("Starting task…");
        ticket = await post<Ticket>(base + "/turns", { ...request, quoteId: quote.quoteId });
      }
      if (enabled.length && ticket.taskId) followExchange({account,studio:id,thread:conversation,request,
        task:ticket.taskId,definitions:enabled,cache});
      const next = fresh();
      if (source) {
        next.refs = refs;
        next.files = draft.files;
        next.previews = draft.previews;
        if (draft.values.word_boxes) next.values.word_boxes = draft.values.word_boxes;
      } else setPdf(undefined);
      onSent(conversation, next);
      void cache.invalidateQueries({ queryKey: invalidateMyTasksQueryKey });
      void cache.invalidateQueries({ queryKey: ["financeSummary", account] });
    } catch (e) {
      fail((e as Error).message);
    } finally {
      pending.current = false;
      setStage("");
      void cache.invalidateQueries({ queryKey: ["studios", account, id] });
    }
  }

  return (
    <form
      className={
        "mx-auto w-full max-w-[46rem] shrink-0 px-3 pt-2 pb-3 sm:px-6 sm:pb-6 [@media(max-height:480px)]:py-1 " +
        (!turns.length ? "my-auto" : "")
      }
      onSubmit={(e) => {
        e.preventDefault();
        void send();
      }}
      onDragOver={(e) => e.preventDefault()}
      onDrop={(e) => {
        e.preventDefault();
        if (!stage && e.dataTransfer.files[0]) void attach(e.dataTransfer.files[0]);
      }}
      onPaste={(e) => {
        if (!stage && e.clipboardData.files[0]) {
          e.preventDefault();
          void attach(e.clipboardData.files[0]);
        }
      }}
    >
      {!turns.length && (
        <div className="mb-6 text-center [@media(max-height:480px)]:hidden">
          <h2 className="text-balance text-2xl font-semibold tracking-tight sm:text-[2rem] sm:leading-tight">
            {welcome(model.pipeline, fields)}
          </h2>
        </div>
      )}
      {error && (
        <Message variant="danger" compact className="mb-2">
          {error}
        </Message>
      )}
      <fieldset
        disabled={!!stage}
        className="min-w-0 rounded-[1.35rem] border border-slate-300 bg-white p-2.5 shadow-[0_3px_15px_-5px_rgba(15,23,42,.14)] transition-colors focus-within:border-indigo-500 focus-within:ring-2 focus-within:ring-indigo-500/10 dark:border-slate-600 dark:bg-slate-900 dark:focus-within:border-indigo-400"
      >
        <div className="max-h-[38dvh] space-y-2 overflow-auto">
          {fields
            .filter((f) => ["text", "json"].includes(f.kind))
            .map((field) => {
              const name = field.name;
              const labels = name === "labels";
              const control = (
                <textarea
                  ref={field === fields.find((f) => f.kind === "text") ? inputRef : undefined}
                  aria-label={name}
                  rows={fields.length === 1 ? 2 : 1}
                  className="block min-h-10 w-full resize-none rounded-md bg-transparent px-2 py-1.5 text-[15px] leading-6 outline-none placeholder:text-slate-500 dark:placeholder:text-slate-400 [field-sizing:content]"
                  placeholder={
                    labels
                      ? "Categories, separated by commas"
                      : name === "prompt"
                        ? enabled.length && field.optional ? "Add a message to use tools…" : "Write a message…"
                        : name.replaceAll("_", " ") + (field.optional ? " (optional)" : "")
                  }
                  value={draft.values[name] ?? ""}
                  onChange={(e) => value(name, e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
                      e.preventDefault();
                      void send();
                    }
                  }}
                />
              );
              if (field.kind === "json" && !labels)
                return (
                  <details
                    key={name}
                    open={name !== "word_boxes" || (!draft.values[name] && !field.optional)}
                    className="text-sm"
                  >
                    <summary>
                      {name.replaceAll("_", " ")} · {fieldDescription(field)}
                    </summary>
                    {control}
                    <Grid text={draft.values[name] ?? ""} onChange={(text) => value(name, text)} />
                    <input
                      type="file"
                      aria-label={"Import " + name}
                      accept=".json,.csv"
                      onChange={(e) => {
                        if (e.target.files?.[0]) void importData(e.target.files[0], name);
                      }}
                    />
                  </details>
                );
              return (
                <div key={name}>
                  {control}
                  {labels && <p className={hintStyle}>Separate labels with commas.</p>}
                </div>
              );
            })}
          {binary.map((field) => {
            const file = draft.files[field.name],
              preview = draft.previews.find((p) => p.name === field.name);
            const image = field.kind === "image" || field.encodedImage;
            const name = file?.name ?? field.name;
            return file || preview ? (
              <div
                key={field.name}
                className={
                  image
                    ? "relative isolate flex w-fit max-w-[min(100%,18rem)] items-center gap-0.5 text-xs font-medium text-slate-700 dark:text-slate-100 " +
                      "before:absolute before:inset-0 before:-z-10 before:rounded-full before:border before:border-slate-300 before:bg-slate-100 " +
                      "dark:before:border-slate-600 dark:before:bg-slate-800 in-data-[device-kind=phone]:before:inset-y-1.5"
                    : "flex items-center gap-2 text-xs"
                }
              >
                <div
                  className={
                    image
                      ? "shrink-0 [&_a]:inline-flex [&_a]:size-8 [&_a]:items-center [&_a]:justify-center [&_a]:rounded-full in-data-[device-kind=phone]:[&_a]:min-w-11"
                      : "max-w-48 [&_img]:max-h-24 [&_video]:max-h-24"
                  }
                >
                  {file ? <LocalPreview file={file} imageIcon={image} /> : preview && <Preview {...preview} imageIcon={image} />}
                </div>
                <span className="truncate" title={image ? name : undefined}>{name}</span>
                <button
                  type="button"
                  className={
                    image
                      ? "inline-flex size-8 shrink-0 items-center justify-center rounded-full text-slate-600 hover:text-slate-950 focus-visible:outline-indigo-500 dark:text-slate-300 dark:hover:text-white"
                      : iconAction
                  }
                  aria-label="Remove file"
                  onClick={() => remove(field.name)}
                >
                  <X size={15} />
                </button>
              </div>
            ) : null;
          })}
        </div>
        <div className="mt-1 flex flex-wrap items-center gap-1">
          {binary.map((field) => (
            <div key={field.name} className="flex items-center">
              <label className={iconAction + " cursor-pointer focus-within:ring"} title={fieldDescription(field)}>
                <Paperclip size={16} />
                Add {field.name}
                {field.optional ? "" : " *"}
                <input
                  type="file"
                  className="sr-only"
                  accept={[...formats(field), ...(documentModel ? ["pdf"] : [])].map((ext) => "." + ext).join(",")}
                  onChange={(e) => {
                    const file = e.target.files?.[0];
                    if (file) void attach(file, field);
                    e.target.value = "";
                  }}
                />
              </label>
              {field.kind === "audio" && compatible(field, "wav") && (
                <button className={iconAction} type="button" onClick={() => void mic(field)}>
                  {recording ? (
                    <>
                      <Square size={15} />
                      Stop
                    </>
                  ) : (
                    <>
                      <Mic size={15} />
                      Record
                    </>
                  )}
                </button>
              )}
            </div>
          ))}
          {documentModel && (
            <label className={hintStyle}>
              Page{" "}
              <input
                type="number"
                min={1}
                className={inputStyle + " max-w-20"}
                value={page}
                onChange={(e) => setPage(+e.target.value)}
                onBlur={() => {
                  if (pdf && page !== pdfPage.current) void attach(pdf, undefined, page);
                }}
              />
            </label>
          )}
          {model.toolPolicy && <ToolPicker allowed={model.toolPolicy.tools} selection={enabled}
            onChange={tools => edit({enabledTools:tools.map(t => t.function.name)})} />}
          {!binary.length && !model.toolPolicy && (
            <span className={hintStyle + " pl-2 max-sm:hidden [@media(max-height:480px)]:hidden"}>
              Shift + Enter for a new line
            </span>
          )}
          <span className={hintStyle + " ml-auto"} role="status">
            {stage || (reviewing ? "Review above" : waiting ? "Waiting for response…" : "")}
          </span>
          <button
            aria-label="Send"
            disabled={!!stage || waiting || recording || missingMessage}
            className={primaryButton + " !rounded-full !p-2"}
          >
            {fields.length ? <ArrowUp size={19} /> : "Generate"}
          </button>
        </div>
      </fieldset>
      {enabled.length > 0 && <p className={hintStyle+" mt-2 text-center"}>
        {model.target === "Personal" ? "Your PCs run the model for free." :
          "A reply can use several inferences"+(model.maxCostUsd ? " at up to $"+model.maxCostUsd+" each." : ", billed separately.")}
        {" "}InfiniteGPU charges nothing for tools.
      </p>}
      {!turns.length && !model.toolPolicy && (
        <p className={hintStyle + " mt-3 text-center [@media(max-height:480px)]:hidden"}>Each send creates one task.</p>
      )}
    </form>
  );
}
