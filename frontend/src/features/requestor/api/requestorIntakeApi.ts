import { apiRequest } from "../../../shared/utils/apiClient";

export interface RequestorIntakeDto {
  measuredAtUtc?: string | null;
  connectedNodes?: number | null;
  totalProvidedTasks?: number | null;
  availableTasks?: number | null;
  completionCountLastHour?: number | null;
  providerEarningsUsd24h?: number | null;
}

export const getRequestorIntake = (signal: AbortSignal) =>
  apiRequest<RequestorIntakeDto>("/api/tasks/requestor-intake", { signal });
