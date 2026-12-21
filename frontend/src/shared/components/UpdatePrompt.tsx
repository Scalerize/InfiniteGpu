import { Message } from "./Message";
import { useEffect, useState } from "react";
import { useLocation } from "react-router-dom";
import * as Dialog from "@radix-ui/react-dialog";
import { ArrowDownToLine, Check, Copy, Download, ShieldCheck } from "lucide-react";
import { requiredDesktopVersion } from "../../../package.json";
import { DesktopBridge } from "../services/DesktopBridge";
import { formatBytes } from "../utils/formatBytes";
import { ProgressBar } from "./ProgressBar";

type Phase = "idle" | "checking" | "downloading" | "verifying" | "canceling" | "ready" | "opened" | "error";
type UpdateState = {
  sequence: number;
  phase: Phase;
  received: number;
  total: number;
  version?: string;
  error?: string;
};
type Current = { version: string; nativeUpdates?: boolean };

const downloadUrl = "https://www.infinite-gpu.scalerize.fr/releases/stable/InfiniteGPU.Desktop-" +
  requiredDesktopVersion + "-x64.msi";
const initial: UpdateState = { phase: "idle", sequence: -1, received: 0, total: 0 };
const primary = "flex w-full items-center justify-center gap-2 rounded-lg bg-indigo-600 px-4 py-2.5 text-sm font-medium text-white hover:bg-indigo-500 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-60";
const secondary = "flex w-full items-center justify-center gap-1.5 rounded-lg px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-100 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-60 dark:text-slate-200 dark:hover:bg-slate-700";

function needsUpdate(current: string) {
  if (!/^\d+(?:\.\d+){1,3}$/.test(current)) return false;
  const parts = current.split(".").map(Number);
  for (const [index, target] of requiredDesktopVersion.split(".").map(Number).entries()) {
    if ((parts[index] ?? 0) !== target) return (parts[index] ?? 0) < target;
  }
  return false;
}

const errors: Record<string, string> = {
  busy: "A job is running. Wait for it to finish before opening the installer.",
  invalid: "The release could not be verified. No installer was opened. Try again later.",
  network: "The connection was interrupted. Check your network and try again.",
  storage: "Couldn’t save the update. Check your available disk space.",
  windows: "Windows stopped this action. Review your Windows security notifications.",
  unavailable: "The update service isn’t available. Try again later.",
};

function LegacyDownload() {
  const [copied, setCopied] = useState(false);
  const [showUrl, setShowUrl] = useState(false);
  async function copy() {
    try {
      await navigator.clipboard.writeText(downloadUrl);
      setCopied(true);
    } catch { setShowUrl(true); }
  }
  return (
    <div className="space-y-2">
      <p className="mb-4 text-sm leading-6 text-slate-600 dark:text-slate-300">
        Download the Windows installer, then quit InfiniteGPU from the system tray before opening it.
        Windows may show an unknown publisher warning.
      </p>
      <a className={primary} href={downloadUrl} rel="noreferrer" target="_blank">
        <Download size={17} /> Download for Windows
      </a>
      <button type="button" className={secondary} onClick={copy}>
        {copied ? <Check size={16} /> : <Copy size={16} />} {copied ? "Link copied" : "Copy download link"}
      </button>
      {showUrl && <input readOnly aria-label="Download link" className="w-full rounded border p-2 text-sm" onFocus={e => e.currentTarget.select()} value={downloadUrl} />}
    </div>
  );
}

function NativeDownload() {
  const [state, setState] = useState(initial);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState(false);
  function accept(next: UpdateState) {
    if (next && Number.isSafeInteger(next.sequence)) {
      setState(old => next.sequence >= old.sequence ? next : old);
      setError(false);
    }
  }
  useEffect(() => {
    let live = true;
    const unsubscribe = DesktopBridge.on<UpdateState>("updates:progress", accept);
    void DesktopBridge.invoke<UpdateState>("updates:status")
      .then(result => { if (live) accept(result); })
      .catch(() => { if (live) setError(true); });
    return () => { live = false; unsubscribe(); };
  }, []);

  async function action(method: "start" | "cancel" | "open") {
    if (pending) return;
    setPending(true);
    try {
      const result = await DesktopBridge.invoke<UpdateState>("updates:" + method);
      if (result) accept(result);
      else setError(true);
    } catch { setError(true); }
    finally { setPending(false); }
  }
  const busy = ["downloading", "checking", "verifying", "canceling"].includes(state.phase);
  const percent = state.phase === "downloading" && state.total > 0
    ? Math.max(0, Math.min(100, Math.floor(100 * state.received / state.total)))
    : undefined;
  const status = state.phase === "checking" ? "Checking the release signature…" :
    state.phase === "verifying" ? "Verifying the installer with Windows…" :
    state.phase === "canceling" ? "Canceling…" :
    state.phase === "downloading" ? "Downloading" :
    state.phase === "ready" ? "Installer verified. Windows will ask before installing." :
    state.phase === "opened" ? "Windows Installer opened." :
    "The app will verify the release signature and the installer before opening it.";
  const reason = error ? "unavailable" : state.error;

  return (
    <div className="space-y-3">
      <div className="space-y-2">
        <div className="flex items-center justify-between gap-2 text-sm text-slate-700 dark:text-slate-200">
          <p role="status" className="leading-6">{status}</p>
          {percent != null && <span className="font-semibold tabular-nums text-indigo-700 dark:text-indigo-300">{percent}%</span>}
        </div>
        {busy && <ProgressBar label="Update download" value={percent} className="h-2 w-full" />}
        {percent != null && <p className="text-xs tabular-nums text-slate-600 dark:text-slate-300">
          {formatBytes(state.received)} of {formatBytes(state.total)}
        </p>}
      </div>
      {reason === "busy" ? (
        <Message variant="warning">{errors.busy}</Message>
      ) : reason && <Message variant="danger">{errors[reason] ?? errors.unavailable}</Message>}
      {busy ? (
        <button type="button" disabled={pending || state.phase === "canceling"} className={secondary} onClick={() => action("cancel")}>Cancel download</button>
      ) : state.phase === "ready" ? (
        <button type="button" disabled={pending} className={primary} onClick={() => action("open")}><ShieldCheck size={17} /> Open installer {state.version}</button>
      ) : state.phase !== "opened" && (
        <button type="button" disabled={pending} className={primary} onClick={() => action("start")}><Download size={17} /> {reason ? "Retry download" : "Download update"}</button>
      )}
    </div>
  );
}

export function UpdatePrompt() {
  const { pathname } = useLocation();
  const [current, setCurrent] = useState<Current | null>(null);
  useEffect(() => {
    if (!DesktopBridge.isAvailable()) return;
    let live = true;
    void DesktopBridge.invoke<Current>("app:getVersion").then(info => {
      if (live && info?.version && needsUpdate(info.version)) setCurrent(info);
    }).catch(() => { /* An older shell may lack app:getVersion. */ });
    return () => { live = false; };
  }, []);

  // An old client must be able to update before signing in. Keep recovery links usable.
  if (!current || /^\/(?:auth\/)?(?:forgot|reset)-password\/?$/i.test(pathname)) return null;
  return (
    <Dialog.Root open>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-[80] bg-slate-950/60 backdrop-blur-sm" />
        <Dialog.Content className="fixed left-1/2 top-1/2 z-[81] max-h-[92dvh] w-[calc(100%-2rem)] max-w-md -translate-x-1/2 -translate-y-1/2 overflow-auto rounded-xl bg-white p-6 text-slate-900 shadow-xl dark:bg-slate-800 dark:text-white">
          <div className="flex items-center gap-3">
            <span className="grid size-11 shrink-0 place-items-center rounded-full bg-indigo-50 text-indigo-600 dark:bg-indigo-950 dark:text-indigo-300">
              <ArrowDownToLine size={22} />
            </span>
            <div>
              <Dialog.Title className="text-lg font-semibold">Update InfiniteGPU</Dialog.Title>
              <Dialog.Description className="text-sm text-slate-500 dark:text-slate-400">
                Version {requiredDesktopVersion} is required to continue.
              </Dialog.Description>
            </div>
          </div>
          <div className="my-4 flex flex-wrap items-center justify-between gap-2 rounded-md bg-slate-50 p-3 text-sm text-slate-600 dark:bg-slate-700/50 dark:text-slate-300">
            <span>Installed version</span><span className="font-mono">{current.version}</span>
          </div>
          {current.nativeUpdates === true ? <NativeDownload /> : <LegacyDownload />}
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
