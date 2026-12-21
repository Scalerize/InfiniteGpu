export type SubtaskStatus = 'Pending' | 'Assigned' | 'Executing' | 'Completed' | 'Failed';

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
  taskType: ProviderTaskType;
  status: SubtaskStatus;
  progress: number;
  estimatedEarnings: number | null;
  resourceRequirements: ResourceSpecification;
  createdAtUtc: string;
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
