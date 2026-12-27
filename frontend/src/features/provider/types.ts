import type { Platform } from "../../shared/host";
import type { HardwareMetrics } from "../../shared/services/DesktopBridge";

export type SubtaskStatus = 'Pending' | 'Assigned' | 'Executing' | 'Completed' | 'Failed';

export type ProviderDevice = Platform & {
  id: string;
  displayName: string | null;
  isCurrent: boolean;
  connected: boolean;
  personalOnly?: boolean;
  busy: boolean;
  lastSeenAtUtc: string | null;
  completedLast24Hours: number;
  measurements?: HardwareMetrics;
}

export type TaskSource = "all" | "network" | "personal";
export type ProviderFilter = { deviceId?: string; source: TaskSource };

export type ProviderTaskType = 'Train' | 'Inference';

export interface ResourceSpecification {
  ramBytes: number;
  videoMemoryBytes: number;
  diskBytes: number;
  minimumNetworkMbps: number;
  minimumComputeTops: number;
  requiresGpu: boolean;
  requiresNpu: boolean;
}

export interface ProviderSubtaskDto {
  id: string;
  taskId: string;
  deviceId?: string;
  personal: boolean;
  taskType: ProviderTaskType;
  status: SubtaskStatus;
  progress: number;
  estimatedEarnings: number | null;
  resourceRequirements: ResourceSpecification;
  createdAtUtc: string;
  startedAtUtc?: string;
  completedAtUtc?: string;
  failedAtUtc?: string;
  durationSeconds?: number | null;
  costUsd?: number | null;
}

export interface ProviderSubtaskExecutionResult {
  subtaskId: string;
  completedAtUtc: string;
  outputSummary: string;
  artifacts: Record<string, unknown>;
}

export interface ProgressEventPayload {
  SubtaskId: string;
  AssignedProviderId: string;
  Progress: number;
  LastHeartbeatAtUtc?: string;
}

export interface SubtaskAcceptedEventPayload {
  SubtaskId: string;
  AssignedProviderId: string;
  Status: SubtaskStatus;
  AssignedAtUtc: string;
}

export interface SubtaskCompleteEventPayload {
  SubtaskId: string;
  AssignedProviderId: string;
  CompletedAtUtc: string;
}

export interface AvailableSubtasksChangedEventPayload {
  SubtaskId: string;
  Status: SubtaskStatus;
  AcceptedByProviderId?: string;
  TimestampUtc: string;
}
