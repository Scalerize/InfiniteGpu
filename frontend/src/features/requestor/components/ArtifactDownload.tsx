import { Message } from "../../../shared/components/Message";
import { useMutation } from "@tanstack/react-query";
import { Check, Download, ExternalLink, FileDown, Loader2 } from "lucide-react";
import { languageModel, readArtifact, storageUrl } from "../artifacts";
import { useEffect, useRef, useState } from "react";
import type { TaskDownload } from "../taskResults";
import { downloadNpy } from "../npyDownload";
import { primaryButton } from "./request/formStyles";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { saveArtifact, saveTaskResult, downloadFailure, type Transfer } from "../saveArtifact";

const linkStyle = "inline-flex items-center gap-1 text-left text-xs font-medium text-indigo-600 hover:text-indigo-500 focus-visible:outline-2 focus-visible:outline-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300";

interface ArtifactDownloadProps {
  reference: string;
  label?: string;
}

export function ArtifactDownload({ reference, label = "Download model" }: ArtifactDownloadProps) {
  const repository = languageModel(reference);
  if (repository) {
    return (
      <a href={reference} className={linkStyle} target="_blank" rel="noopener noreferrer">
        <ExternalLink className="h-3.5 w-3.5" />
        Revision {repository.revision.slice(0, 8)}
      </a>
    );
  }
  if (!readArtifact(reference) && !storageUrl(reference, import.meta.env.DEV))
    return <Message variant="danger" compact announce={false}>File unavailable</Message>;

  return <DownloadButton target={reference} label={label} />;
}

export function DownloadButton({ target, label }: { target: string | TaskDownload; label: string }) {
  const [transfer, setTransfer] = useState<Transfer>();
  const batch = useRef<AbortController | null>(null);
  useEffect(() => () => batch.current?.abort(), []);
  const request = useMutation({
    mutationFn: async () => {
      if (typeof target === "string") return saveArtifact(target, setTransfer);
      const parts = target.file.numpyParts;
      if (!parts) return saveTaskResult(target, setTransfer);
      const job = new AbortController();
      batch.current = job;
      const cancel = () => job.abort();
      setTransfer({ cancel });
      try {
        await downloadNpy(target.taskId, target.file.name, parts, job.signal, index =>
          setTransfer({ cancel, percent: Math.floor((index - 1) * 100 / parts.length) }));
        return "saved";
      } catch (reason) {
        if (job.signal.aborted || (reason instanceof DOMException && reason.name === "AbortError")) return "canceled";
        throw reason;
      } finally { batch.current = null; }
    },
    onSettled: () => setTransfer(undefined),
    retry: false,
    gcTime: 0,
  });
  const result = typeof target !== "string";
  const parts = result && target.file.numpyParts;
  const saved = request.data === "saved";
  const reset = request.reset;
  useEffect(() => {
    if (!result || !saved) return;
    const timeout = window.setTimeout(reset, 3500);
    return () => window.clearTimeout(timeout);
  }, [result, saved, reset]);
  if (result) return (
    <div className="flex flex-wrap items-center justify-end gap-2">
      {transfer && <button type="button" className={linkStyle} onClick={transfer.cancel}>Cancel</button>}
      <button type="button" onClick={() => request.mutate()} disabled={request.isPending}
        aria-label={`Download ${label}`} aria-busy={request.isPending}
        className={`inline-flex h-10 w-32 items-center justify-center gap-2 tabular-nums ${saved
          ? "rounded-lg bg-emerald-700 text-sm font-semibold text-white hover:bg-emerald-800 focus-visible:outline-2 focus-visible:outline-emerald-500"
          : primaryButton}`}>
        {request.isPending ? <Loader2 size={16} className="motion-safe:animate-spin" /> :
          saved ? <Check size={17} /> : <Download size={16} />}
        {request.isPending ? transfer?.percent == null ? "Saving…" : `${transfer.percent}%` : saved ? "Saved" : "Download"}
      </button>
      <span className="sr-only" role="status">{saved ?
        parts ? `Verified all ${parts.length} microbatches.` : `Saved ${label}` : ""}</span>
      {request.isError && <Message variant="danger" compact className="w-full max-w-64">
        {parts && request.error.message.includes("SHA-256") ? "SHA-256 check failed. The file was discarded." : downloadFailure(request.error)}
      </Message>}
    </div>
  );
  return (
    <div className="flex flex-col items-start gap-1">
      <button type="button" className={linkStyle} disabled={request.isPending} onClick={() => request.mutate()}>
        {request.isPending
          ? <Loader2 className="h-3.5 w-3.5 shrink-0 motion-safe:animate-spin" />
          : <FileDown className="h-3.5 w-3.5 shrink-0" />}
        <span className="[overflow-wrap:anywhere]">{label}</span>
      </button>
      {transfer && <span className="flex max-w-full flex-wrap items-center gap-2 text-xs tabular-nums text-slate-600 dark:text-slate-300">
        <ProgressBar label={label} value={transfer.percent} className="h-1.5 w-16" />
        <span role="status">{transfer.percent == null ? "Saving…" : transfer.percent + "%"}</span>
        <button type="button" className={linkStyle} onClick={transfer.cancel}>Cancel</button>
      </span>}
      {request.data === "saved" && <span role="status" className="text-xs text-emerald-700 dark:text-emerald-300">Saved</span>}
      {request.isError && <Message variant="danger" compact className="max-w-56">
        {downloadFailure(request.error)}
      </Message>}
    </div>
  );
}
