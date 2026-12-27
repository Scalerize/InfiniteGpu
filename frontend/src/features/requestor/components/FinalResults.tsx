import { useQuery } from "@tanstack/react-query";
import { AudioLines, Box, File, FileCode2, FileText, Film, Image, Table2 } from "lucide-react";
import { formatBytes } from "../../../shared/utils/formatBytes";
import { useAuthStore } from "../../auth/stores/authStore";
import { getTaskResults } from "../api/taskEvidence";
import { requestKeys } from "../queries/pages";
import { DownloadButton } from "./ArtifactDownload";
import { ArtifactPreview } from "./ArtifactPreview";
import { Payload } from "./Payload";
import { hintStyle, textButton } from "./request/formStyles";
import { GeneratedText } from "./GeneratedText";

function fileIcon(format: string) {
  switch (format) {
    case "wav": case "flac": case "mp3": case "ogg": return AudioLines;
    case "png": case "jpg": case "jpeg": case "webp": case "bmp": return Image;
    case "mp4": case "avi": case "webm": return Film;
    case "glb": case "ply": case "obj": case "stl": return Box;
    case "npy": case "npz": case "safetensors": case "csv": return Table2;
    case "json": case "jsonl": return FileCode2;
    case "txt": return FileText;
    default: return File;
  }
}

export function FinalResults({ taskId }: { taskId: string }) {
  const owner = useAuthStore(state => state.user?.id) ?? "";
  const results = useQuery({
    queryKey: [...requestKeys.account(owner), taskId, "results"],
    queryFn: ({ signal }) => getTaskResults(taskId, signal),
    enabled: !!owner,
    staleTime: Infinity,
    gcTime: 30_000,
    retry: 1,
  });
  const files = results.data ?? [];
  const single = files.length === 1;
  return (
    <section aria-label="Final results" className="min-w-0 rounded-xl bg-indigo-50 px-4 py-3 dark:bg-indigo-400/10">
      {results.isLoading && <p role="status" className={hintStyle}>Loading final results…</p>}
      {!results.isLoading && !files.length && <div className="flex flex-wrap items-center justify-between gap-2">
        <p role="status" className="text-sm text-slate-800 dark:text-slate-200">Couldn’t load the final results.</p>
        <button type="button" className={textButton} disabled={results.isFetching} onClick={() => void results.refetch()}>Try again</button>
      </div>}
      {files.length > 1 && <h3 className="mb-3 text-sm font-semibold text-slate-900 dark:text-slate-100">Final results</h3>}
      <div className="divide-y divide-indigo-200/80 dark:divide-indigo-300/15">
        {files.map((file, index) => {
          const label = `${file.name}.${file.format}`;
          const Icon = fileIcon(file.format);
          const size = file.bytes != null && file.bytes > 0 ? formatBytes(file.bytes) : null;
          return (
            <div key={index} className="min-w-0 space-y-3 py-3 first:pt-0 last:pb-0">
              <div className="flex flex-wrap items-center justify-between gap-3 sm:flex-nowrap">
                <div className="flex min-w-0 items-center gap-3">
                  <span className="grid size-10 shrink-0 place-items-center rounded-full bg-indigo-100 text-indigo-700 dark:bg-indigo-400/15 dark:text-indigo-300">
                    <Icon size={22} strokeWidth={1.8} aria-hidden="true" />
                  </span>
                  <div className="min-w-0">
                    <p className="select-text text-sm font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-slate-50">{label}</p>
                    {(single || size) && <p className={hintStyle}>
                      {single && "Final result"}{single && size && <span aria-hidden="true" className="mx-1.5">·</span>}{size}
                    </p>}
                  </div>
                </div>
                <div className="flex max-w-full shrink-0 flex-wrap items-center justify-end gap-2 max-sm:w-full">
                  {file.fileUrl && <ArtifactPreview reference={file.fileUrl} label={label} checksum={file.sha256} action />}
                  <DownloadButton target={{ taskId, index, file }} label={label} />
                </div>
              </div>
              {file.textDecoder && <GeneratedText owner={owner} taskId={taskId} file={file} files={files} />}
              {file.payload != null && <Payload text={file.payload} expanded={!file.textDecoder}
                label={file.textDecoder ? "Token IDs" : file.format === "txt" ? "Generated text" : "Content"} />}
            </div>
          );
        })}
      </div>
    </section>
  );
}
