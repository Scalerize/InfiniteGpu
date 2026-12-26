import assert from "node:assert/strict";
import test from "node:test";
import { QueryClient } from "@tanstack/react-query";
import { activityPercent, recordProgress } from "../src/features/requestor/taskActivity.ts";
import { requestKeys } from "../src/features/requestor/queries/pages.ts";

const taskId = "job";
const at = seconds => new Date(Date.UTC(2026, 0, 1, 0, 0, seconds)).toISOString();
const update = (id, second, progress, assigned, language) => ({
  subtask: { id, taskId, assignedAtUtc: assigned == null ? undefined : at(assigned).slice(0, -1) },
  progress, lastHeartbeatAtUtc: at(second), language,
});
const text = (completed, content) => ({ phase: "inference", completed, total: 4, text: content });

test("a fresh assignment clears a previous reply even when the leader keeps the same id", () => {
  let live = recordProgress(undefined, update("a", 1, 5, 0));
  live = recordProgress(live, update("a", 3, 73, null, text(3, "old")));
  live = recordProgress(live, update("b", 4, 9, 0));
  assert.equal(live.language.text, "old");
  assert.equal(activityPercent(live, 2), 75);

  live = recordProgress(live, update("a", 10, 5, 9));
  assert.equal(live.language, undefined);
  assert.deepEqual(Object.keys(live.steps), ["a"]);
  assert.equal(activityPercent(live, 1), 5);
  assert.equal(recordProgress(live, update("b", 8, 95, 0)), live);
  live = recordProgress(live, update("a", 12, 31, null, text(1, "new")));
  assert.equal(live.language.text, "new");
  assert.equal(activityPercent(live, 1), 25);
});

test("the first new peer clears obsolete progress while simultaneous peers stay visible", () => {
  const first = recordProgress(undefined, update("a", 2, 68, null, text(3, "old")));
  const peer = recordProgress(first, update("c", 6, 5, 5));
  assert.equal(peer.language, undefined);
  assert.equal(activityPercent(peer, 2), undefined);
  const both = recordProgress(peer, update("d", 7, 9, 5));
  assert.equal(activityPercent(both, 2), 7);
  assert.equal(activityPercent(both), 7);
  assert.equal(recordProgress(both, update("a", 4, 95, null, text(4, "old answer"))), both);
});

test("changing leader without receiving its first heartbeat resets the loss history", () => {
  const step = (id, second, loss) => update(id, second, 25, null,
    { phase: "training", completed: 1, total: 5, loss });
  const old = recordProgress(undefined, step("a", 1, 20));
  const next = recordProgress(old, step("c", 3, 4));
  assert.deepEqual(next.losses, [4]);
  assert.equal(recordProgress(next, step("a", 2, 10)), next);
});

test("a single remaining worker uses its newest progress and an unchanged heartbeat advances the timestamp", () => {
  let live = recordProgress(undefined, update("older", 2, 45));
  live = recordProgress(live, update("current", 5, 9));
  live = recordProgress(live, update("current", 8, 9));
  assert.equal(recordProgress(live, update("current", 6, 6)), live);
  assert.equal(activityPercent(live, 1), 9);
  assert.equal(activityPercent(undefined), undefined);
});

test("a history refresh also invalidates a linked request outside the loaded page, scoped to its owner", async () => {
  const cache = new QueryClient();
  const detail = requestKeys.detail("owner", taskId);
  const other = requestKeys.detail("someone-else", taskId);
  const activity = requestKeys.progress("owner", taskId);
  for (const key of [detail, other, activity]) cache.setQueryData(key, {});
  await cache.invalidateQueries({ queryKey: requestKeys.account("owner") });
  assert.equal(cache.getQueryState(detail).isInvalidated, true);
  assert.equal(cache.getQueryState(other).isInvalidated, false);
  assert.equal(cache.getQueryState(activity).isInvalidated, false);
  cache.clear();
});
