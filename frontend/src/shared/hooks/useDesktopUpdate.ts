import { useCallback, useEffect, useRef, useState } from "react";
import { requiredDesktopVersion } from "../../../package.json";
import { DesktopBridge } from "../services/DesktopBridge";

export type DesktopRelease = { version: string; nativeUpdates?: boolean; backgroundUpdates?: boolean };
type Action = "start" | "cancel" | "open";
const phases = ["idle", "checking", "downloading", "verifying", "canceling", "ready", "opened", "error"] as const;
type UpdateState = {
  sequence: number;
  phase: (typeof phases)[number];
  received?: number;
  total?: number;
  version?: string;
  error?: string;
};

const initial: UpdateState = { phase: "idle", sequence: -1 };

function isVersion(value: unknown): value is string {
  return typeof value === "string" && /^\d{1,5}(?:\.\d{1,5}){1,3}$/.test(value);
}

function newerThan(installed: string, version: string) {
  const left = installed.split(".").map(Number);
  const right = version.split(".").map(Number);
  for (let i = 0; i < 4; i++) {
    const difference = (right[i] ?? 0) - (left[i] ?? 0);
    if (difference) return difference > 0;
  }
  return false;
}

export function useDesktopRelease(recovery: boolean) {
  const [release, setRelease] = useState<DesktopRelease | null>(null);
  useEffect(() => {
    if (release || recovery || !DesktopBridge.isAvailable()) return;
    let active = true;
    void DesktopBridge.invoke<DesktopRelease>("app:getVersion").then(info => {
      if (!active || !isVersion(info?.version)) return;
      if (newerThan(info.version, requiredDesktopVersion) ||
          (info.nativeUpdates === true && info.backgroundUpdates === true)) setRelease(info);
    }).catch(() => { /* An unknown shell must not be offered an arbitrary fallback. */ });
    return () => { active = false; };
  }, [release, recovery]);
  return release;
}

// Keep the native session alive across route changes, including while its UI is collapsed.
export function useDesktopUpdate(installed: string) {
  const required = newerThan(installed, requiredDesktopVersion);
  const [state, setState] = useState(initial);
  const [pending, setPending] = useState<Action | null>(null);
  const [disconnected, setDisconnected] = useState(false);
  const latest = useRef(initial);
  const inFlight = useRef(false);

  const accept = useCallback((next: UpdateState, reply = false) => {
    if (!next || !Number.isSafeInteger(next.sequence) || next.sequence < 0 ||
        !phases.includes(next.phase)) return false;
    const previous = latest.current;
    // Busy can be returned by an open command without advancing the native sequence.
    if (next.sequence < previous.sequence || (!reply && next.sequence === previous.sequence)) return true;
    if (next.version != null && (!isVersion(next.version) || !newerThan(installed, next.version))) return false;
    if ((next.phase === "ready" || next.phase === "opened") && !next.version) return false;
    // Cancel and some failures omit the version. Keep an announced update available for retry.
    const snapshot = {
      ...next, version: next.version ?? previous.version,
      error: typeof next.error === "string" && next.error ? next.error : undefined,
    };
    latest.current = snapshot;
    setState(snapshot);
    setDisconnected(false);
    return true;
  }, [installed]);

  const action = useCallback(async (method: Action) => {
    if (inFlight.current) return;
    inFlight.current = true;
    setPending(method);
    const sequence = latest.current.sequence;
    try {
      const reply = await DesktopBridge.invoke<UpdateState>("updates:" + method);
      if (!accept(reply, true) && latest.current.sequence === sequence) setDisconnected(true);
    } catch {
      if (latest.current.sequence === sequence) setDisconnected(true);
    } finally {
      inFlight.current = false;
      setPending(null);
    }
  }, [accept]);

  useEffect(() => {
    let active = true;
    const unsubscribe = DesktopBridge.on<UpdateState>("updates:progress", update => {
      if (active) accept(update);
    });
    void DesktopBridge.invoke<UpdateState>("updates:status").then(status => {
      if (!active) return;
      const firstState = latest.current === initial;
      if (!accept(status)) {
        if (firstState) setDisconnected(true);
        return;
      }
      // Only a fresh idle response can start a download. A delayed status must never
      // restart canceled work, open an installer or interrupt native background updates.
      if (firstState && required && status.phase === "idle" && !status.error) void action("start");
    }).catch(() => {
      if (active && latest.current === initial) setDisconnected(true);
    });
    return () => { active = false; unsubscribe(); };
  }, [accept, action, required]);

  const version = state.version ?? (required ? requiredDesktopVersion : undefined);
  const visible = version != null && (state.sequence >= 0 || disconnected);
  return { state, version, visible, pending, action, disconnected, required };
}
