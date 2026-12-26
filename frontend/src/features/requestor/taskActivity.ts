import { utcToLocalTime } from "../../shared/utils/dateTime.ts";
import type { LanguageProgress, SubtaskProgressUpdate } from "./types.ts";

interface LiveStep {
  percent: number;
  time: number;
}

export interface TaskActivity {
  language?: LanguageProgress;
  leader?: string;
  since?: number;
  losses: number[];
  steps: Record<string, LiveStep>;
}

export function progressPercent(value?: number | null): number {
  return typeof value === "number" && Number.isFinite(value)
    ? Math.max(0, Math.min(100, Math.round(value))) : 0;
}

export function activityPercent(activity?: TaskActivity, expected?: number): number | undefined {
  if (!activity) return;
  if (activity.language) return 100 * activity.language.completed / activity.language.total;
  const steps = Object.values(activity.steps);
  if (!steps.length) return;
  if (expected === 1) return steps.reduce((a, b) => a.time > b.time ? a : b).percent;
  if (expected != null && steps.length !== expected) return;
  return steps.reduce((sum, step) => sum + step.percent, 0) / steps.length;
}

export function recordProgress(previous: TaskActivity | undefined, event: SubtaskProgressUpdate): TaskActivity | undefined {
  const id = event.subtask.id;
  const prior = previous?.steps[id];
  const time = utcToLocalTime(event.lastHeartbeatAtUtc ?? 0).getTime() || 0;
  if (!id || !Number.isFinite(event.progress) || time < (previous?.since ?? 0) || (prior && prior.time > time))
    return previous;
  const report = event.language;
  const valid = report && report.total > 0 && report.completed >= 0 &&
    report.completed <= report.total && (report.phase === "training" || report.phase === "inference");
  const leaderStep = previous?.leader ? previous.steps[previous.leader] : undefined;
  if (valid && leaderStep && time < leaderStep.time) return previous;

  // A retry can replace the leader or grant a fresh lease to the same subtask.
  // Siblings in a cooperative group are assigned together, before any token.
  const assigned = utcToLocalTime(event.subtask.assignedAtUtc ?? 0).getTime() || 0;
  const restart = (assigned > 0 && ((prior && assigned > prior.time) || (leaderStep && assigned > leaderStep.time))) ||
    (valid && previous?.leader && previous.leader !== id);
  const current = restart ? undefined : previous;
  const since = restart ? assigned || time : current?.since;
  const leader = valid ? id : current?.leader;
  const language = valid ? report : current?.language;
  const percent = progressPercent(event.progress);
  if (!restart && prior?.time === time && prior.percent === percent && current?.language === language) return previous;
  const steps = { ...current?.steps, [id]: { percent, time } };
  let losses = current?.losses ?? [];
  if (valid && report.phase === "training" && typeof report.loss === "number" && Number.isFinite(report.loss)) {
    if (current?.language && current.language.completed > report.completed) losses = [];
    else if (current?.language?.completed === report.completed) losses = losses.slice(0, -1);
    losses = [...losses.slice(-63), report.loss];
  }
  // Long-running SGD jobs can produce thousands of retired shard IDs.
  if (!prior && Object.keys(steps).length > 512) {
    const newest = Object.entries(steps).sort((a, b) => b[1].time - a[1].time).slice(0, 256);
    return { language, leader, since, losses, steps: Object.fromEntries(newest) };
  }
  return { language, leader, since, losses, steps };
}
