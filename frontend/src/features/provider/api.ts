import { apiRequest } from '../../shared/utils/apiClient';
import type { ProviderSubtaskDto, ProviderSubtaskExecutionResult } from './types';
import { mapHubSubtaskToProviderSubtask } from './utils/subtaskMapper';

export interface ProviderCursor { cursorUtc: string; cursorId: string }
export const providerPageSize = 50;

export async function fetchProviderSubtasks(
  device: string | null, cursor: ProviderCursor | null, signal: AbortSignal
) {
  const params = new URLSearchParams({ take: String(providerPageSize) });
  if (device) params.set("identifier", device);
  if (cursor) {
    params.set("cursorUtc", cursor.cursorUtc);
    params.set("cursorId", cursor.cursorId);
  }
  const route = device ? "device" : "available";
  const data = await apiRequest<unknown[]>(`/api/subtasks/${route}?${params}`, { signal });
  return data.map(item => {
    const row = mapHubSubtaskToProviderSubtask(item);
    if (!row) throw new Error("Unrecognized assignment.");
    return row;
  });
}

export function nextProviderPage(rows: ProviderSubtaskDto[], _pages: unknown, cursor: ProviderCursor | null) {
  const last = rows.at(-1);
  if (rows.length < providerPageSize || !last || cursor?.cursorId === last.id) return;
  return { cursorUtc: last.createdAtUtc, cursorId: last.id };
}

export const acceptSubtask = (subtaskId: string) =>
  apiRequest<void, undefined>(`/api/subtasks/${subtaskId}/accept`, {
    method: 'POST'
  });

export const completeSubtask = (subtaskId: string, results: ProviderSubtaskExecutionResult) =>
  apiRequest<void, { ResultsJson: string }>(`/api/subtasks/${subtaskId}/complete`, {
    method: 'POST',
    body: {
      ResultsJson: JSON.stringify(results)
    }
  });
