import { apiRequest } from "../../shared/utils/apiClient";
import type {
  RequestorTaskDto,
  RequestorTaskStatus,
  LanguagePlan,
  LanguageTaskRequest,
  Partitioning,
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

export const generateTaskUploadUrl = (payload: GenerateTaskUploadUrlRequest, signal?: AbortSignal) =>
  apiRequest<GenerateTaskUploadUrlResponse, GenerateTaskUploadUrlRequest>(
    "/api/tasks/upload-url",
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
  resources?: { requiresGpu: true } | { requiresNpu: true };
  training?: TrainingOptions & {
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


export const createTask = (payload: CreateTaskRequestBody, signal?: AbortSignal) =>
  apiRequest<RequestorTaskDto, CreateTaskRequestBody>("/api/tasks/create", {
    method: "POST",
    body: payload,
    signal,
  });

export const planLanguage = (payload: LanguageTaskRequest, signal?: AbortSignal) =>
  apiRequest<LanguagePlan, LanguageTaskRequest>("/api/tasks/language/plan", {
    method: "POST",
    body: payload,
    signal,
  });

export const createLanguage = (payload: LanguageTaskRequest, signal?: AbortSignal) =>
  apiRequest<RequestorTaskDto, LanguageTaskRequest>("/api/tasks/language", {
    method: "POST",
    body: payload,
    signal,
  });

export const getMyTasks = async (status?: RequestorTaskStatus, signal?: AbortSignal, skip = 0) => {
  const params = `?skip=${skip}&take=${pageSize}` + (status ? `&status=${encodeURIComponent(status)}` : "");
  const rows = await apiRequest<RequestorTaskDto[]>(`/api/tasks/my-tasks${params}`, { signal });
  return rows.map(readTask);
};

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
