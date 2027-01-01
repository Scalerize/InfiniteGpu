import { Message } from "./Message";
import { useId, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import { ArrowDownToLine, Check, ChevronUp, Copy, Download, RotateCw, ShieldCheck, TriangleAlert } from "lucide-react";
import { requiredDesktopVersion } from "../../../package.json";
import { formatBytes } from "../utils/formatBytes";
import { ProgressBar } from "./ProgressBar";

import { useDesktopRelease, useDesktopUpdate, type DesktopRelease } from "../hooks/useDesktopUpdate";

const downloadUrl = "https://www.infinite-gpu.scalerize.fr/releases/stable/InfiniteGPU.Desktop-" +
  requiredDesktopVersion + "-x64.exe";

const errors: Record<string, string> = {
  busy: "A job is running or a file is being saved. Wait for it to finish, then try again.",
  install: "Windows couldn’t finish the update. Your previous version is still installed.",
  invalid: "The release could not be verified. No installer was opened. Try again later.",
  network: "The connection was interrupted. Check your network and try again.",
  storage: "Couldn’t save the update. Check your available disk space.",
  windows: "Could not save or verify the file. Check your folder permissions and Windows security notifications.",
  unavailable: "The update service isn’t available. Try again later.",
};

const actionStyle = "inline-flex shrink-0 items-center justify-center gap-1.5 rounded-lg px-3 py-2 text-sm font-medium focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 disabled:opacity-60";
const installStyle = actionStyle + " bg-indigo-600 text-white hover:bg-indigo-500";
const controlStyle = actionStyle + " text-indigo-700 hover:bg-indigo-50 dark:text-indigo-300 dark:hover:bg-indigo-950";
const updateBar = "shrink-0 border-t border-slate-200 bg-white text-slate-800 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-100";

function InstallerDownload({ manual = false, repair = false }: { manual?: boolean; repair?: boolean }) {
  const downloadStyle = controlStyle + " border border-indigo-200 dark:border-indigo-800";
  const [copyState, setCopyState] = useState<"idle" | "copied" | "manual">("idle");
  const copied = copyState === "copied";
  async function copy() {
    try {
      await navigator.clipboard.writeText(downloadUrl);
      setCopyState("copied");
    } catch { setCopyState("manual"); }
  }
  return (
    <div className="space-y-2">
      <div className="flex flex-wrap items-center gap-x-5 gap-y-1">
        <div className="space-y-1 text-xs leading-4 sm:text-sm">
          <div role={manual ? "status" : "alert"} className="font-medium text-slate-800 dark:text-slate-100">
            <p>{repair ? "Run setup once to repair automatic updates." :
              manual ? "Install this update manually" : errors.install}</p>
          </div>
          <p>Quit InfiniteGPU from the system tray before running setup.</p>
        </div>
        <div className="flex flex-wrap items-center gap-1 sm:ml-auto">
          <a className={downloadStyle + " max-sm:px-2 max-sm:text-xs"}
            href={downloadUrl} rel="noopener noreferrer" target="_blank">
            <Download aria-hidden size={16} /> Download setup {requiredDesktopVersion}
          </a>
          <button type="button" className={controlStyle + " max-sm:px-2 max-sm:text-xs"}
            onClick={copy} aria-live="polite">
            {copied ? <Check aria-hidden size={16} /> : <Copy aria-hidden size={16} />}
            {copied ? "Link copied" : "Copy link"}
          </button>
        </div>
      </div>
      {copyState === "manual" && <label className="flex flex-col gap-1 text-xs">
        <span>Copy this link and paste it into your browser.</span>
        <textarea readOnly autoFocus rows={3} aria-label="Download link"
          className="w-full resize-none rounded-md border border-slate-300 bg-white px-2 py-1.5 font-mono leading-4 break-all text-slate-800 focus-visible:outline-2 focus-visible:outline-indigo-500 sm:field-sizing-content dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100"
          onFocus={e => e.currentTarget.select()} onClick={e => e.currentTarget.select()} value={downloadUrl} />
      </label>}
    </div>
  );
}

function ManualUpdate() {
  return <section aria-label="InfiniteGPU update" className={updateBar + " max-h-[50dvh] overflow-auto px-4 py-3 sm:px-7"}>
    <InstallerDownload manual />
  </section>;
}

function NativeDownload({ current, hidden }: { current: DesktopRelease; hidden: boolean }) {
  const { state, version, visible, pending, action, disconnected, required } = useDesktopUpdate(current.version);
  const [expanded, setExpanded] = useState<boolean>();
  const toggle = useRef<HTMLButtonElement>(null);
  const detailsId = useId();
  if (!visible || hidden) return null;

  const background = current.backgroundUpdates === true;
  const { phase, received = 0, total = 0 } = state;
  const restarting = pending === "open" || phase === "opened";
  const busy = ["downloading", "checking", "verifying", "canceling"].includes(phase);
  const percent = phase === "downloading" && Number.isSafeInteger(total) && total > 0 &&
    Number.isSafeInteger(received) && received >= 0 && received <= total
    ? Math.floor(100 * received / total) : undefined;
  const reason = restarting ? null : disconnected ? "unavailable" : state.error ?? (phase === "error" ? "unavailable" : null);
  // These two releases called CheckPolicy instead of Save. Retrying cannot fix the installed client.
  const repair = required && reason === "windows" && ["2.0.4.0", "2.0.5.0"].includes(current.version);
  const error = reason && Object.hasOwn(errors, reason) ? errors[reason] : errors.unavailable;
  const showDetails = expanded ?? (Boolean(reason) || (!background && phase === "ready"));
  const label = {
    idle: "Update available", checking: "Checking for updates…", downloading: "Downloading update",
    verifying: "Verifying update…", canceling: "Canceling…", ready: "Update ready",
    opened: "Installing update…",
    error: "Update interrupted",
  }[restarting ? "opened" : phase];
  const hint = {
    idle: "Download the update when you’re ready. You can keep working while it downloads.",
    checking: "Checking the release signature…",
    downloading: percent == null ? "You can keep working while the update downloads."
      : `${formatBytes(received)} of ${formatBytes(total)}`,
    verifying: "Verifying the update with Windows…",
    canceling: "The download will stop shortly.",
    ready: "Save your work. Restart will apply the update and reopen InfiniteGPU.",
    opened: "InfiniteGPU will restart automatically when installation finishes.",
    error: "",
  }[restarting ? "opened" : phase];
  const Icon = restarting ? RotateCw : reason ? TriangleAlert : phase === "ready" ? ShieldCheck : ArrowDownToLine;
  const toggleName = showDetails ? "Hide update details" : "Show update details";
  function run(method: Parameters<typeof action>[0]) {
    // Keep keyboard focus in the bar when the action is disabled or replaced.
    toggle.current?.focus({ preventScroll: true });
    if (method === "open") setExpanded(undefined);
    void action(method);
  }

  return (
    <section aria-label="InfiniteGPU update" className={updateBar}
      onKeyDown={event => {
        if (event.key !== "Escape" || !showDetails) return;
        event.stopPropagation();
        setExpanded(false);
        toggle.current?.focus();
      }}>
      {(busy || restarting) && <ProgressBar label={restarting ? "Update installation" : "Update download"}
        value={restarting ? undefined : percent} className="h-1 w-full" />}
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
          {restarting || repair ? null : busy ? (
            <button type="button" disabled={pending != null || phase === "canceling"} className={controlStyle}
              onClick={() => run("cancel")}>Cancel<span className="sr-only sm:not-sr-only"> download</span></button>
          ) : phase === "ready" ? (
            <button type="button" disabled={pending != null} className={installStyle}
              onClick={() => run("open")}>
              <RotateCw aria-hidden="true" size={15} className="hidden sm:inline" />
              Restart
            </button>
          ) : (
            <button type="button" disabled={pending != null} className={controlStyle}
              onClick={() => run("start")}>{reason ? "Retry download" : "Download update"}</button>
          )}
        </div>
      </div>
      <div id={detailsId} hidden={!showDetails} className={`space-y-2 overflow-auto px-4 pb-3 text-sm text-slate-600 sm:px-7 dark:text-slate-300 ${repair || reason === "install" ? "max-h-[42dvh]" : "max-h-[30dvh]"}`}>
        <p className="text-xs tabular-nums">Installed {current.version} · Update {version}</p>
        {repair || (reason === "install" && required) ? <InstallerDownload repair={repair} /> : reason &&
          <Message compact variant={reason === "busy" ? "warning" : "danger"}>{error}</Message>}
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
  if (current.velopack && current.nativeUpdates === true) return <NativeDownload current={current} hidden={recovery} />;
  return recovery ? null : <ManualUpdate />;
}
