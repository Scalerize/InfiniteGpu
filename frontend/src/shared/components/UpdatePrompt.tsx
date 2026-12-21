import { Message } from "./Message";
import { useId, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import * as Dialog from "@radix-ui/react-dialog";
import { ArrowDownToLine, Check, ChevronUp, Copy, Download, RotateCw, ShieldCheck, TriangleAlert } from "lucide-react";
import { requiredDesktopVersion } from "../../../package.json";
import { formatBytes } from "../utils/formatBytes";
import { ProgressBar } from "./ProgressBar";

import { useDesktopRelease, useDesktopUpdate, type DesktopRelease } from "../hooks/useDesktopUpdate";

const downloadUrl = "https://www.infinite-gpu.scalerize.fr/releases/stable/InfiniteGPU.Desktop-" +
  requiredDesktopVersion + "-x64.msi";
const primary = "flex w-full items-center justify-center gap-2 rounded-lg bg-indigo-600 px-4 py-2.5 text-sm font-medium text-white hover:bg-indigo-500 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-60";
const secondary = "flex w-full items-center justify-center gap-1.5 rounded-lg px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-100 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-60 dark:text-slate-200 dark:hover:bg-slate-700";

const errors: Record<string, string> = {
  busy: "A job is running or a file is being saved. Wait for it to finish, then try again.",
  install: "Windows couldn’t finish the update. Your previous version is still installed. Save your work and retry.",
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

const actionStyle = "inline-flex shrink-0 items-center justify-center gap-1.5 rounded-lg px-3 py-2 text-sm font-medium focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-60";
const installStyle = actionStyle + " bg-indigo-600 text-white hover:bg-indigo-500";
const controlStyle = actionStyle + " text-indigo-700 hover:bg-indigo-50 dark:text-indigo-300 dark:hover:bg-indigo-950";

function NativeDownload({ current, hidden }: { current: DesktopRelease; hidden: boolean }) {
  const { state, version, visible, pending, action, disconnected } = useDesktopUpdate(current.version);
  const [expanded, setExpanded] = useState<boolean>();
  const toggle = useRef<HTMLButtonElement>(null);
  const detailsId = useId();
  if (!visible || hidden) return null;

  const background = current.backgroundUpdates === true;
  const { phase, received = 0, total = 0 } = state;
  const busy = ["downloading", "checking", "verifying", "canceling"].includes(phase);
  const percent = phase === "downloading" && Number.isSafeInteger(total) && total > 0 &&
    Number.isSafeInteger(received) && received >= 0 && received <= total
    ? Math.floor(100 * received / total) : undefined;
  const reason = disconnected ? "unavailable" : state.error ?? (phase === "error" ? "unavailable" : null);
  const error = reason && Object.hasOwn(errors, reason) ? errors[reason] : errors.unavailable;
  const showDetails = expanded ?? (Boolean(reason) || (!background && phase === "ready"));
  const label = {
    idle: "Update available", checking: "Checking for updates…", downloading: "Downloading update",
    verifying: "Verifying update…", canceling: "Canceling…", ready: "Update ready",
    opened: background ? "Restarting InfiniteGPU…" : "Windows Installer opened.",
    error: "Update interrupted",
  }[phase];
  const hint = {
    idle: "Download the update when you’re ready. You can keep working while it downloads.",
    checking: "Checking the release signature…",
    downloading: percent == null ? "You can keep working while the update downloads."
      : `${formatBytes(received)} of ${formatBytes(total)}`,
    verifying: "Verifying the installer with Windows…",
    canceling: "The download will stop shortly.",
    ready: background
      ? "Save your work before restarting. InfiniteGPU will reopen after the update."
      : "This update opens Windows Installer. Finish setup and reopen InfiniteGPU. Future updates will restart the app for you.",
    opened: background ? "InfiniteGPU will reopen when installation finishes." : "Finish setup, then reopen InfiniteGPU.",
    error: "",
  }[phase];
  const Icon = reason ? TriangleAlert : phase === "ready" ? ShieldCheck : ArrowDownToLine;
  const toggleName = showDetails ? "Hide update details" : "Show update details";
  function run(method: Parameters<typeof action>[0]) {
    // Keep keyboard focus in the bar when the action is disabled or replaced.
    toggle.current?.focus({ preventScroll: true });
    if (method === "open") setExpanded(undefined);
    void action(method);
  }

  return (
    <section aria-label="InfiniteGPU update" className="shrink-0 border-t border-slate-200 bg-white text-slate-800 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-100"
      onKeyDown={event => {
        if (event.key !== "Escape" || !showDetails) return;
        event.stopPropagation();
        setExpanded(false);
        toggle.current?.focus();
      }}>
      {busy && <ProgressBar label="Update download" value={percent} className="h-1 w-full" />}
      <div className="flex items-center gap-2 px-2 py-1.5 sm:gap-4 sm:px-5">
        <button ref={toggle} type="button" aria-expanded={showDetails} aria-controls={detailsId}
          aria-label={toggleName} title={toggleName} onClick={() => setExpanded(!showDetails)}
          className="flex min-w-0 items-center gap-2 rounded-lg px-2 py-2 text-left text-sm hover:bg-slate-100 focus-visible:outline-2 focus-visible:outline-indigo-500 dark:hover:bg-slate-800">
          <Icon aria-hidden="true" size={17} className={reason ? "shrink-0 text-amber-700 dark:text-amber-400" : "shrink-0 text-indigo-600 dark:text-indigo-300"} />
          <span className="font-medium leading-tight">{reason ? "Update needs attention" : label}</span>
          <span className="hidden tabular-nums text-slate-600 sm:inline dark:text-slate-300">{version}</span>
          <ChevronUp aria-hidden="true" size={16} className={showDetails ? "shrink-0 rotate-180" : "shrink-0"} />
        </button>
        <span role="status" className="sr-only">{reason ? "Update needs attention" : label} {version}</span>
        <div className="ml-auto flex shrink-0 items-center gap-1 sm:gap-4">
          {percent != null && <span className="text-sm font-semibold tabular-nums text-indigo-700 dark:text-indigo-300">{percent}%</span>}
          {busy ? (
            <button type="button" disabled={pending != null || phase === "canceling"} className={controlStyle}
              onClick={() => run("cancel")}>Cancel<span className="sr-only sm:not-sr-only"> download</span></button>
          ) : phase === "ready" ? (
            <button type="button" disabled={pending != null} className={installStyle}
              onClick={() => run("open")}>
              {background && <RotateCw aria-hidden="true" size={15} className="hidden sm:inline" />}
              {background ? "Restart to update" : "Open installer"}
            </button>
          ) : phase !== "opened" && (
            <button type="button" disabled={pending != null} className={controlStyle}
              onClick={() => run("start")}>{reason ? "Retry download" : "Download update"}</button>
          )}
        </div>
      </div>
      <div id={detailsId} hidden={!showDetails} className="max-h-[30dvh] space-y-2 overflow-auto px-4 pb-3 text-sm text-slate-600 sm:px-7 dark:text-slate-300">
        <p className="text-xs tabular-nums">Installed {current.version} · Update {version}</p>
        {reason && <Message compact variant={reason === "busy" ? "warning" : "danger"}>{error}</Message>}
        {!reason && hint && <p>{hint}</p>}
      </div>
    </section>
  );
}

export function UpdatePrompt() {
  const { pathname } = useLocation();
  const recovery = /^\/(?:auth\/)?(?:forgot|reset)-password\/?$/i.test(pathname);
  const current = useDesktopRelease(recovery);
  if (!current) return null;
  if (current.nativeUpdates === true) return <NativeDownload current={current} hidden={recovery} />;
  if (recovery) return null;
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
          <LegacyDownload />
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
