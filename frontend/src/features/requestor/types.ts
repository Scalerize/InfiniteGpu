export const RequestorTaskType = {
  Train: 0,
  Inference: 1
} as const;
export type RequestorTaskType = (typeof RequestorTaskType)[keyof typeof RequestorTaskType];

export const RequestorTaskStatus = {
  Pending: 'Pending',
  Assigned: 'Assigned',
  InProgress: 'InProgress',
  Completed: 'Completed',
  Failed: 'Failed'
} as const;
export type RequestorTaskStatus = (typeof RequestorTaskStatus)[keyof typeof RequestorTaskStatus];

export const RequestorPartitionCompilationStatus = {
  Pending: 0,
  InProgress: 1,
  Completed: 2,
  Failed: 3
} as const;
export type RequestorPartitionCompilationStatus = (typeof RequestorPartitionCompilationStatus)[keyof typeof RequestorPartitionCompilationStatus];

export const RequestorInferencePayloadType = {
  Json: 'Json',
  Text: 'Text',
  Binary: 'Binary'
} as const;
export type RequestorInferencePayloadType =
  (typeof RequestorInferencePayloadType)[keyof typeof RequestorInferencePayloadType];

export interface RequestorTaskResourceSpecification {
  gpuUnits: number;
  cpuCores: number;
  diskGb: number;
  networkGb: number;
}

export interface RequestorTaskInferenceBindingDto {
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  payload?: string | null;
  fileUrl?: string | null;
  maxLength?: number | null;
  padding?: boolean | null;
}

export interface RequestorTaskInferenceDto {
  prompt?: string;
  bindings: Array<RequestorTaskInferenceBindingDto>;
  outputs?: Array<RequestorTaskInferenceOutputBindingDto>;
}

export interface RequestorTaskInferenceOutputBindingDto {
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  fileFormat?: string | null;
}

export interface RequestorTaskTrainingBindingDto {
  tensorName: string;
  payloadType: RequestorInferencePayloadType;
  payload?: string | null;
  fileUrl?: string | null;
}

export interface RequestorTaskTrainingDto {
  inputs: Array<RequestorTaskTrainingBindingDto>;
  outputs: Array<RequestorTaskTrainingBindingDto>;
}

export interface RequestorTaskDto {
  id: string;
  personal?: boolean;
  mixed?: boolean;
  name?: string | null;
  type: RequestorTaskType;
  modelUrl: string;
  optimizerModelUrl?: string | null;
  checkpointUrl?: string | null;
  evalModelUrl?: string | null;
  fillBindingsViaApi: boolean;
  train?: {
    epochs: number;
    batchSize: number;
  } | null;
  inference?: RequestorTaskInferenceDto | null;
  training?: RequestorTaskTrainingDto | null;
  resources?: RequestorTaskResourceSpecification;
  dataSizeGb?: number;
  status: RequestorTaskStatus;
  partitionStatus?: RequestorPartitionCompilationStatus;
  estimatedCost: number;
  viaApi?: boolean;
  synthetic?: boolean;
  studioConversationId?: string;
  templateId?: string;
  templateVersion?: number;
  createdAt: string;
  updatedAt?: string | null;
  completedAt?: string | null;
  lastProgressAtUtc?: string | null;
  lastHeartbeatAtUtc?: string | null;
  subtasksCount: number;
  completedSubtasksCount?: number;
  failedSubtasksCount?: number;
  activeSubtasksCount?: number;
  completionPercent?: number;
  durationSeconds?: number | null;
  costUsd?: number | null;
}

export interface RequestorTask {
  id: string;
  label: string;
  artifactName: string;
  artifactUrl: string;
  type: RequestorTaskType;
  status: RequestorTaskStatus;
  partitionStatus: RequestorPartitionCompilationStatus;
  createdAt: string;
  updatedAt?: string | null;
  completedAt?: string | null;
  durationLabel: string;
  subtasksCount: number;
  cost: number;
  inferenceBindings: Array<RequestorTaskInferenceBindingDto>;
  completionPercent?: number;
}

export const SubtaskStatus = {
  Pending: 'Pending',
  Assigned: 'Assigned',
  Executing: 'Executing',
  Completed: 'Completed',
  Failed: 'Failed'
} as const;
export type SubtaskStatus = (typeof SubtaskStatus)[keyof typeof SubtaskStatus];

export interface SubtaskTimelineEventDto {
  id: string;
  eventType: string;
  message?: string | null;
  metadataJson?: string | null;
  createdAtUtc: string;
}

export interface InputArtifactDto {
  tensorName: string;
  fileFormat?: string | null;
  payloadType: string;
  fileUrl?: string | null;
  payload?: string | null;
}

export interface OutputArtifactDto {
  tensorName: string;
  sha256?: string | null;
  training?: CheckpointReport | null;
  payloadType: string;
  fileUrl?: string | null;
  fileFormat?: string | null;
  payload?: string | null;
}

export interface SubtaskDto {
  id: string;
  taskId: string;
  status: SubtaskStatus;
  taskType?: RequestorTaskType;
  progress?: number;
  executionSpec?: ExecutionSpec | null;
  partition?: { topologyLevel: number; isTerminal: boolean; partitionKey?: string } | null;
  createdAtUtc: string;
  assignedAtUtc?: string | null;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
  failedAtUtc?: string | null;
  failureReason?: string | null;
  durationSeconds?: number | null;
  costUsd?: number | null;
  executionArtifactsUrl?: string | null;
  outputArtifactBundleUri?: string | null;
  timeline: Array<SubtaskTimelineEventDto>;
  inputArtifacts: Array<InputArtifactDto>;
  outputArtifacts: Array<OutputArtifactDto>;
}

export interface TrainingBudget {
  maxTrainingSteps: number;
  maxCostUsd: number;
  quoteId: string;
}

export interface LanguageTaskRequest extends Partial<TrainingBudget> {
  taskId: string;
  precision?: "float32" | "bfloat16" | "auto";
  type: RequestorTaskType;
  name?: string;
  model: string;
  revision?: string;
  prompt: string;
  workerCount: number;
  maxNewTokens?: number;
  contextTokens: number;
  epochs?: number;
  sequencesPerStep?: number;
  jsonLines?: boolean;
  datasetBytes?: number;
  datasetUrl?: string;
  datasetSha256?: string;
  adapterRank?: number;
  learningRate?: number;
  resumeFromTaskId?: string;
}

export interface LanguageStage {
  model: string;
  revision: string;
  index: number;
  count: number;
  firstLayer: number;
  layerCount: number;
  totalLayers: number;
  peakBytes: number;
  diskBytes: number;
  adapterRank: number;
}

export interface LanguagePlan {
  model: string;
  precision?: "float32" | "bfloat16";
  sequenceCount?: number;
  revision: string;
  queued: boolean;
  workersOnline: number;
  contextTokens: number;
  totalModelBytes: number;
  sequencesPerStep?: number;
  concurrentSequences?: number;
  chunkTokens?: number;
  scratchBytes?: number;
  stages: LanguageStage[];
}

export interface LanguageProgress {
  phase: 'inference' | 'training';
  completed: number;
  total: number;
  version: number;
  loss?: number | null;
  gradientNorm?: number | null;
  text?: string | null;
}

export interface AdapterSource {
  taskId: string;
  name: string;
  model: string;
  revision: string;
  rank: number;
}

export interface Partitioning {
  enabled: true;
  targetStageMemoryBytes: number;
  requestedStageCount: number;
  tensorParallel?: boolean;
  microBatchCount: number;
  guidance?: 1 | 2;
  warmReplicaCount?: number;
}

export interface DistributedTraining {
  enabled: boolean;
  workerCount: number;
  localEpochs: number;
  aggregationStrategy: 'synchronous-sgd' | 'local-sgd';
}

export interface TrainingOptions {
  epochs: number;
  batchSize: number;
  learningRate?: number;
  gradientAccumulationSteps: number;
  distributed?: DistributedTraining;
}

export interface TrainingRound {
  index: number;
  epochOffset: number;
  epochCount: number;
  totalEpochs: number;
  localEpochs: number;
  globalBatchSize?: number | null;
  batchOffset: number;
  expectedSamples?: number | null;
  isSynchronous: boolean;
  isFinal: boolean;
  writesCompact: boolean;
}

export interface CheckpointReport {
  encoding?: string;
  roundIndex: number;
  shardIndex: number;
  sampleCount: number;
  totalSampleCount: number;
  batchCount: number;
  optimizerSteps: number;
  meanLoss: number;
  checkpointBytes: number;
}

export interface ExecutionSpec {
  runMode?: string | null;
  language?: LanguageStage | null;
  trainingRound?: TrainingRound | null;
  trainConfig?: TrainingOptions | null;
  shard?: { index: number; count: number; fraction: number } | null;
  partitioning?: Partitioning | null;
}

export interface SubtaskProgressUpdate {
  subtask: Pick<SubtaskDto, 'taskId' | 'id' | 'assignedAtUtc'>;
  progress: number;
  language?: LanguageProgress | null;
  lastHeartbeatAtUtc?: string;
}
