import type { LanguageProgress, SubtaskProgressUpdate } from "./types.ts";

interface LiveStep {
  percent: number;
  time: number;
}

export interface TaskActivity {
  language?: LanguageProgress;
  losses: number[];
  steps: Record<string, LiveStep>;
}

export function progressPercent(value?: number | null): number {
  return typeof value === "number" && Number.isFinite(value)
    ? Math.max(0, Math.min(100, Math.round(value))) : 0;
}

export function recordProgress(previous: TaskActivity | undefined, event: SubtaskProgressUpdate): TaskActivity | undefined {
  const id = event.subtask.id;
  const prior = previous?.steps[id];
  const time = Date.parse(event.lastHeartbeatAtUtc ?? "") || 0;
  if (!id || !Number.isFinite(event.progress) || (prior && prior.time > time)) return previous;
  const percent = progressPercent(event.progress);
  const report = event.language;
  const language = report && report.total > 0 && report.completed >= 0 &&
    report.completed <= report.total && (report.phase === "training" || report.phase === "inference")
    ? report : previous?.language;
  if (prior?.percent === percent && previous?.language === language) return previous;
  const steps = { ...previous?.steps, [id]: { percent, time } };
  let losses = previous?.losses ?? [];
  if (report && report === language && report.phase === "training" &&
      typeof report.loss === "number" && Number.isFinite(report.loss)) {
    if (previous?.language && previous.language.completed > report.completed) losses = [];
    else if (previous?.language?.completed === report.completed) losses = losses.slice(0, -1);
    losses = [...losses.slice(-63), report.loss];
  }
  // Long-running SGD jobs can produce thousands of retired shard IDs.
  if (!prior && Object.keys(steps).length > 512) {
    const newest = Object.entries(steps).sort((a, b) => b[1].time - a[1].time).slice(0, 256);
    return { language, losses, steps: Object.fromEntries(newest) };
  }
  return { language, losses, steps };
}
