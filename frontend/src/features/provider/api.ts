import { host, platformOf } from "../../shared/host";
import { apiRequest } from '../../shared/utils/apiClient';
import { normalizeHardwareMetrics } from "../../shared/services/DesktopBridge";
import type { ProviderDevice, ProviderFilter, ProviderSubtaskDto, ProviderSubtaskExecutionResult } from './types';
import { mapHubSubtaskToProviderSubtask } from './utils/subtaskMapper';

export interface ProviderCursor { cursorUtc: string; cursorId: string }
export const providerPageSize = 50;

type DeviceResponse = Omit<ProviderDevice, "measurements" | "operatingSystem" | "deviceKind"> & {
  operatingSystem?: string;
  deviceKind?: string;
  measurements?: Parameters<typeof normalizeHardwareMetrics>[0] | null;
};

export function rememberDevice(identifier: string) {
  return apiRequest<void>("/api/subtasks/devices", {
    method: "PUT",
    body: { identifier, operatingSystem: host.operatingSystem },
  });
}

export async function fetchProviderDevices(identifier: string | null, signal: AbortSignal) {
  const params = new URLSearchParams();
  if (identifier) params.set("identifier", identifier);
  const devices: ProviderDevice[] = [];
  const cursors = new Set<string>();
  for (;;) {
    const page = await apiRequest<{ items: DeviceResponse[]; next?: string | null }>(
      `/api/subtasks/devices?${params}`, { signal });
    for (const { measurements, ...device } of page.items) {
      const platform = platformOf(device.isCurrent ? host : device) ??
        { deviceKind: "desktop", operatingSystem: "windows" } as const;
      devices.push({ ...device, ...platform,
        measurements: measurements ? normalizeHardwareMetrics(measurements, platform) : undefined });
    }
    if (!page.next) return devices;
    if (cursors.has(page.next)) throw new Error("Repeated device cursor.");
    cursors.add(page.next);
    params.set("after", page.next);
  }
}

export async function fetchProviderSubtasks(
  filter: ProviderFilter | null, cursor: ProviderCursor | null, signal: AbortSignal
) {
  const params = new URLSearchParams({ take: String(providerPageSize) });
  if (filter?.deviceId) params.set("deviceId", filter.deviceId);
  if (filter && filter.source !== "all") params.set("personal", String(filter.source === "personal"));
  if (cursor) {
    params.set("cursorUtc", cursor.cursorUtc);
    params.set("cursorId", cursor.cursorId);
  }
  const route = filter ? "history" : "available";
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
