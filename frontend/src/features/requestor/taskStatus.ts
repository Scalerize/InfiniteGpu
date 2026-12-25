import { RequestorTaskStatus, RequestorTaskType, SubtaskStatus } from "./types.ts";
import type { RequestorTaskDto, SubtaskDto } from "./types.ts";

// HTTP uses named enums. The hub and earlier APIs can send numeric ordinals.
function readStatus<T extends string>(raw: unknown, values: readonly T[]): T {
  const match = values.find((value, index) => value === raw || index === raw);
  if (!match) throw new Error("Unrecognized task status. Update the app and try again.");
  return match;
}

function readType(raw: unknown) {
  if (raw === RequestorTaskType.Train || raw === "Train") return RequestorTaskType.Train;
  if (raw === RequestorTaskType.Inference || raw === "Inference") return RequestorTaskType.Inference;
  throw new Error("Unrecognized task type. Update the app and try again.");
}

export function readTask(row: RequestorTaskDto): RequestorTaskDto {
  return {
    id: row.id,
    name: row.name,
    modelUrl: row.modelUrl,
    optimizerModelUrl: row.optimizerModelUrl,
    checkpointUrl: row.checkpointUrl,
    evalModelUrl: row.evalModelUrl,
    fillBindingsViaApi: row.fillBindingsViaApi,
    personal: row.personal === true,
    mixed: row.mixed === true,
    viaApi: row.viaApi,
    templateId: row.templateId,
    studioConversationId: row.studioConversationId,
    templateVersion: row.templateVersion,
    synthetic: row.synthetic,
    inference: row.inference,
    training: row.training,
    createdAt: row.createdAt,
    estimatedCost: row.estimatedCost,
    durationSeconds: row.durationSeconds,
    completionPercent: row.completionPercent,
    subtasksCount: row.subtasksCount,
    type: readType(row.type),
    status: readStatus(row.status, Object.values(RequestorTaskStatus)),
  };
}

export function readSubtask(row: SubtaskDto): SubtaskDto {
  return {
    id: row.id,
    taskId: row.taskId,
    durationSeconds: row.durationSeconds,
    createdAtUtc: row.createdAtUtc,
    startedAtUtc: row.startedAtUtc,
    completedAtUtc: row.completedAtUtc,
    assignedAtUtc: row.assignedAtUtc,
    failedAtUtc: row.failedAtUtc,
    failureReason: row.failureReason,
    costUsd: row.costUsd,
    progress: row.progress,
    partition: row.partition,
    executionSpec: row.executionSpec && {
      runMode: row.executionSpec.runMode,
      language: row.executionSpec.language,
      trainingRound: row.executionSpec.trainingRound,
      trainConfig: row.executionSpec.trainConfig,
      shard: row.executionSpec.shard,
      partitioning: row.executionSpec.partitioning,
    },
    taskType: row.taskType == null ? undefined : readType(row.taskType),
    status: readStatus(row.status, Object.values(SubtaskStatus)),
    inputArtifacts: row.inputArtifacts ?? [],
    outputArtifacts: row.outputArtifacts ?? [],
    timeline: row.timeline ?? [],
  };
}

export const hasFinished = (status: RequestorTaskStatus | SubtaskStatus) =>
  status === "Completed" || status === "Failed";
