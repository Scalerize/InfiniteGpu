import { useEffect, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Headphones, ImageIcon, Play } from "lucide-react";
import { DialogShell } from "../../../shared/components/DialogShell";
import { readArtifact } from "../artifacts";
import { resolveArtifact } from "../resolveArtifact";
import { useAuthStore } from "../../auth/stores/authStore";
import { hintStyle, textButton } from "./request/formStyles";

async function loadMedia(reference: string, audio: boolean, checksum: string | undefined, signal: AbortSignal) {
  const url = await resolveArtifact(reference, signal);
  const response = await fetch(url, { signal, redirect: "error", cache: "no-store", credentials: "omit", referrerPolicy: "no-referrer" });
  const length = Number(response.headers.get("content-length"));
  const limit = 32 * 1024 ** 2;
  if (!response.ok || !response.body || length > limit) {
    await response.body?.cancel();
    throw new Error("Media unavailable.");
  }
  const reader = response.body.getReader();
  const parts: BlobPart[] = [];
  let size = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    size += value.byteLength;
    if (size > limit) {
      await reader.cancel();
      throw new Error("Preview size limit reached.");
    }
    parts.push(value);
  }
  const blob = new Blob(parts, { type: audio ? "audio/wav" : "image/png" });
  const bytes = new Uint8Array(await blob.slice(0, 24).arrayBuffer());
  const view = new DataView(bytes.buffer);
  if (bytes.length < 24 || (audio
    ? view.getUint32(0) !== 0x52494646 || view.getUint32(8) !== 0x57415645
    : view.getUint32(0) !== 0x89504e47 || view.getUint32(4) !== 0x0d0a1a0a ||
      view.getUint32(16) * view.getUint32(20) > 16_777_216))
    throw new Error("Unsupported media.");
  if (checksum) {
    const hash = new Uint8Array(await crypto.subtle.digest("SHA-256", await blob.arrayBuffer()));
    if (Array.from(hash, b => b.toString(16).padStart(2, "0")).join("") !== checksum.toLowerCase())
      throw new Error("Unexpected content.");
  }
  return blob;
}

interface Props { reference: string; label: string; checksum?: string | null }

function Player({ reference, label, checksum, audio }: Props & { audio: boolean }) {
  const owner = useAuthStore(state => state.user?.id);
  const [failed, setFailed] = useState(false);
  const [source, setSource] = useState("");
  const file = useQuery({ queryKey: ["artifact-preview", owner, reference, checksum],
    queryFn: ({ signal }) => loadMedia(reference, audio, checksum ?? undefined, signal),
    gcTime: 0, staleTime: Infinity, retry: false });
  useEffect(() => {
    if (!file.data) return;
    const url = URL.createObjectURL(file.data);
    setSource(url);
    return () => URL.revokeObjectURL(url);
  }, [file.data]);
  if (failed || file.isError) return <p role="status" className={hintStyle}>Preview unavailable. Download the file to open it.</p>;
  if (!source) return <p className={hintStyle} role="status">Preparing preview…</p>;
  return audio ? <audio controls aria-label={label} src={source} className="w-full" onError={() => setFailed(true)} /> :
    <img alt={label} src={source} className="mx-auto max-h-[60dvh] object-contain" onError={() => setFailed(true)} />;
}

export function ArtifactPreview({ action, ...props }: Props & { action?: boolean }) {
  const [open, setOpen] = useState(false);
  const file = readArtifact(props.reference);
  if (!file || file.fileType !== 2 || !["wav", "png"].includes(file.fileExtension)) return null;
  const audio = file.fileExtension === "wav";
  const Icon = audio ? action ? Play : Headphones : ImageIcon;
  const style = action
    ? "inline-flex h-10 items-center gap-2 rounded-lg border border-indigo-200 bg-white/70 px-3 text-sm font-medium text-indigo-700 hover:bg-white focus-visible:outline-2 focus-visible:outline-indigo-500 dark:border-indigo-300/25 dark:bg-transparent dark:text-indigo-200 dark:hover:bg-indigo-400/15"
    : `!text-xs ${textButton}`;
  return <>
    <button className={style} type="button" onClick={() => setOpen(true)}>
      <Icon size={action ? 16 : 14} /> {audio ? "Listen" : "Preview"}
    </button>
    {open && <DialogShell open managedFocus title={props.label} badgeLabel={audio ? "Audio" : "Image"}
      closeLabel="Close preview" onDismiss={() => setOpen(false)} containerClassName="!max-w-2xl">
      <Player {...props} audio={audio} />
    </DialogShell>}
  </>;
}
