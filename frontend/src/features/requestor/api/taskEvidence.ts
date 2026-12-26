import { apiRequest } from "../../../shared/utils/apiClient";
import type { TaskResultFile } from "../taskResults";

export const getTaskResults = (taskId: string, signal: AbortSignal) =>
  apiRequest<TaskResultFile[]>(`/api/tasks/${encodeURIComponent(taskId)}/results`, { signal });

export interface DecoderNode {
  streamWeights: boolean;
  phaseWeights: boolean;
  sliceWeightRows: boolean;
  part?: number | null;
  parts?: number | null;
  heads?: number | null;
  neurons?: number | null;
  tokens?: number | null;
}

export interface ExecutionNode {
  decoder?: DecoderNode | null;
  subtaskId: string;
  pc?: string | null;
  incident?: "Error" | "Interrupted" | "Cancelled" | "Stopped" | null;
  phase: string;
  level: number;
  firstLayer?: number | null;
  lastLayer?: number | null;
  stage?: number | null;
  itemIndex: number;
  itemCount: number;
  attempt: number;
  predecessors: string[];
  replacedBy?: string | null;
  chargedUsd: string;
}

export interface Topology {
  taskId: string;
  devices: number;
  nodes: ExecutionNode[];
}

export interface ReceiptLine {
  ownDevice?: boolean;
  subtaskId: string;
  chargedUsd: string;
  providerUsd: string;
  activeSeconds?: number;
  normalizedSeconds?: number;
  engine?: string;
  phase?: string;
  ramBytes?: number;
  videoBytes?: number;
  inputUnits?: number;
  outputUnits?: number;
}

export interface TaskReceipt {
  taskId: string;
  templateId?: string;
  version?: number;
  synthetic: boolean;
  profile?: string;
  unit?: string;
  rateVersion?: string;
  maxTrainingSteps?: number | null;
  billedTrainingSteps?: number | null;
  maximumUsd: string;
  chargedUsd: string;
  reservedUsd: string;
  feeUsd: string;
  providerUsd: string;
  lines: ReceiptLine[];
}

export const getTopology = (taskId: string, signal: AbortSignal) =>
  apiRequest<Topology>(`/api/tasks/${encodeURIComponent(taskId)}/topology`, { signal });
export const getReceipt = (taskId: string, signal: AbortSignal) =>
  apiRequest<TaskReceipt>(`/api/tasks/${encodeURIComponent(taskId)}/receipt`, { signal });
