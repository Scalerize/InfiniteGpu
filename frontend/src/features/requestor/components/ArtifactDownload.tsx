import { Message } from "../../../shared/components/Message";
import { useMutation } from "@tanstack/react-query";
import { ExternalLink, FileDown, Loader2 } from "lucide-react";
import { languageModel, readArtifact, storageUrl } from "../artifacts";
import { useState } from "react";
import { ProgressBar } from "../../../shared/components/ProgressBar";
import { saveArtifact, downloadFailure, type Transfer } from "../saveArtifact";

const linkStyle = "inline-flex items-center gap-1 text-left text-xs font-medium text-indigo-600 hover:text-indigo-500 focus-visible:outline-2 focus-visible:outline-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300";

interface ArtifactDownloadProps {
  reference: string;
  label?: string;
}

export function ArtifactDownload({ reference, label = "Download model" }: ArtifactDownloadProps) {
  const [transfer, setTransfer] = useState<Transfer>();
  const request = useMutation({
    mutationFn: () => saveArtifact(reference, setTransfer),
    onSettled: () => setTransfer(undefined),
    retry: false,
    gcTime: 0,
  });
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
