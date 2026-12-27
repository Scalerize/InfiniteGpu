import { requireCreation } from "../../shared/host";
import { apiRequest } from "../../shared/utils/apiClient";
import type { ModelRequest, Quote } from "../access/contracts";
import { runBase, type RunTarget } from "./runTarget";
import type { Source } from "./requestDraft";
import type { graphResources } from "./requestDraft";
import type {
  RequestorTaskDto,
  RequestorTaskStatus,
  LanguagePlan,
  LanguageTaskRequest,
  Partitioning,
  TrainingBudget,
  TrainingOptions,
  SubtaskDto,
} from "./types";

import { readSubtask, readTask } from "./taskStatus";
import { pageSize } from "./queries/pages";

export const TaskUploadFileType = {
  Model: 0,
  Input: 1,
  Output: 2
} as const;
export type TaskUploadFileType = (typeof TaskUploadFileType)[keyof typeof TaskUploadFileType];

export const TaskType = {
  Train: 0,
  Inference: 1
} as const;
export type TaskType = (typeof TaskType)[keyof typeof TaskType];

export interface GenerateTaskUploadUrlRequest {
  taskId: string;
  subtaskId: string;
  inputName: string;
  fileExtension: string;
  fileType: TaskUploadFileType;
}

export interface GenerateTaskUploadUrlResponse {
  blobUri: string;
  uploadUri: string;
  expiresAtUtc: string;
}

export const generateTaskUploadUrl = (target: RunTarget, payload: GenerateTaskUploadUrlRequest, signal: AbortSignal) =>
  apiRequest<GenerateTaskUploadUrlResponse, GenerateTaskUploadUrlRequest>(
    `${runBase[target]}/tasks/upload-url`,
    {
      method: "POST",
      body: payload,
      signal,
    }
  );

export type InferencePayloadType = "Json" | "Text" | "Binary";

export interface CreateTaskRequestBody {
  taskId: string;
  name?: string;
  type: TaskType;
  modelUrl: string;
  optimizerModelUrl?: string;
  checkpointUrl?: string;
  evalModelUrl?: string;
  fillBindingsViaApi: boolean;
  initialSubtaskId?: string;
  inference?: {
    bindings: Array<{
      tensorName: string;
      payloadType: InferencePayloadType;
      payload: string | null;
      fileUrl: string | null;
      maxLength?: number | null;
      padding?: boolean | null;
    }>;
    outputs?: Array<{
      tensorName: string;
      payloadType: InferencePayloadType;
      fileFormat?: string;
    }>;
  };
  partitioning?: Partitioning;
  resources?: ReturnType<typeof graphResources>;
  training?: TrainingOptions & Partial<TrainingBudget> & {
    capturedSgd?: import("../../shared/services/DesktopBridge").CapturedSgd;
    sampleCount?: number;
    inputs: Array<{
      tensorName: string;
      payloadType: InferencePayloadType;
      fileUrl: string | null;
    }>;
    outputs: Array<{
      tensorName: string;
      payloadType: InferencePayloadType;
      fileUrl: string | null;
    }>;
  };
}

interface TrainingQuoteRequest {
  taskId: string;
  source: Source;
  maxTrainingSteps: number;
}

export const quoteModel = (target: RunTarget, body: ModelRequest, signal: AbortSignal) =>
  apiRequest<Quote>(`${runBase[target]}/model-runs/quote`, { method: "POST", signal, body });

export const executeModel = (target: RunTarget, body: ModelRequest, signal: AbortSignal) => {
  requireCreation();
  return apiRequest<{ taskId: string; status: string }>(`${runBase[target]}/model-runs`, {
    method: "POST", signal, body, headers: { "Idempotency-Key": body.taskId },
  });
};

export const quoteTraining = (target: RunTarget, payload: TrainingQuoteRequest, signal: AbortSignal) =>
  apiRequest<Quote, TrainingQuoteRequest>(`${runBase[target]}/tasks/training/quote`, { method: "POST", body: payload, signal });

export const createTask = (target: RunTarget, payload: CreateTaskRequestBody, signal: AbortSignal) => {
  requireCreation();
  return apiRequest<RequestorTaskDto, CreateTaskRequestBody>(`${runBase[target]}/tasks/create`, {
    method: "POST",
    body: payload,
    signal,
  });
};

export const planLanguage = (target: RunTarget, payload: LanguageTaskRequest, signal: AbortSignal) =>
  apiRequest<LanguagePlan, LanguageTaskRequest>(`${runBase[target]}/tasks/language/plan`, {
    method: "POST",
    body: payload,
    signal,
  });

export const createLanguage = (target: RunTarget, payload: LanguageTaskRequest, signal: AbortSignal) => {
  requireCreation();
  return apiRequest<RequestorTaskDto, LanguageTaskRequest>(`${runBase[target]}/tasks/language`, {
    method: "POST",
    body: payload,
    signal,
  });
};

export const getMyTasks = async (status?: RequestorTaskStatus, signal?: AbortSignal, skip = 0) => {
  const params = `?skip=${skip}&take=${pageSize}` + (status ? `&status=${encodeURIComponent(status)}` : "");
  const rows = await apiRequest<RequestorTaskDto[]>(`/api/tasks/my-tasks${params}`, { signal });
  return rows.map(readTask);
};

export const getRequestTotals = (signal: AbortSignal) =>
  apiRequest<{ active: number; requested24h: number; completed24h: number; chargedUsd: number }>(
    "/api/tasks/my-tasks/summary", { signal });

export const getTask = async (taskId: string, signal?: AbortSignal) =>
  readTask(await apiRequest<RequestorTaskDto>(`/api/tasks/${encodeURIComponent(taskId)}`, { signal }));

export const getTaskSubtasks = async (taskId: string, signal?: AbortSignal, skip = 0) => {
  const rows = await apiRequest<SubtaskDto[]>(
    `/api/tasks/${encodeURIComponent(taskId)}/subtasks?skip=${skip}&take=${pageSize}`,
    { signal }
  );
  return rows.map(readSubtask);
};

export const getSubtask = async (taskId: string, workId: string, skip: number, signal?: AbortSignal) =>
  readSubtask(await apiRequest<SubtaskDto>(
    `/api/tasks/${encodeURIComponent(taskId)}/subtasks/${encodeURIComponent(workId)}?skip=${skip}&take=${pageSize}`,
    { signal }
  ));

export const cancelTask = (taskId: string) =>
  apiRequest<{ cancelled: boolean }>(`/api/tasks/${encodeURIComponent(taskId)}/cancel`, {
    method: "POST",
  });
