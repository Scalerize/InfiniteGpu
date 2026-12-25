import type { Partitioning, RequestorTaskStatus } from "../requestor/types";

export interface ModelField {
  name: string;
  kind: "json" | "text" | "binary" | "image" | "audio";
  format?: string | null;
  maxBytes?: number;
  optional?: boolean;
  dataType?: string;
  shape?: number[];
  fixed?: unknown;
}

export interface ModelSignature {
  source: "onnx" | "language" | "pipeline";
  model: string;
  revision?: string;
  inputs: ModelField[];
  outputs: ModelField[];
  pipeline?: string;
  modelBytes?: number;
  architecture?: string;
  license?: string;
  distributed?: boolean;
  runtime?: string;
}

export interface TemplateDefinition extends ModelSignature {
  target?: "Network" | "Mixed" | "Personal";
  contextTokens?: number;
  maxNewTokens?: number;
  precision?: string;
  workerCount?: number;
  resources?: { requiresGpu?: boolean; requiresNpu?: boolean; ramBytes?: number };
  partitioning?: Partitioning;
  maxItems: number;
  maxCostUsd?: number;
}

export interface Template {
  id: string;
  name: string;
  state: "Draft" | "Published" | "Paused" | "Archived";
  keyId?: string;
  revision: number;
  publishedVersion?: number;
  latestVersion: number;
  updatedAtUtc: string;
  legacyTaskId?: string;
  runs: number;
}

export interface TemplateDetails {
  template: Template;
  definition: TemplateDefinition;
  version: number;
}

export interface KeyOptions {
  name: string;
  templatesOnly: boolean;
  synthetic: boolean;
  expiresAtUtc?: string;
  monthlyLimitUsd?: number;
}

export interface KeyInfo extends Omit<KeyOptions, "monthlyLimitUsd"> {
  id: string;
  prefix: string;
  isActive: boolean;
  createdAtUtc: string;
  lastUsedAtUtc?: string;
  monthlyLimitUsd?: string;
  usedUsd: string;
  rotatedFromId?: string;
  templates: number;
}
export interface IssuedKey { id: string; prefix: string; secret: string }

export interface Activity {
  taskId: string;
  name?: string;
  templateId?: string;
  templateVersion?: number;
  keyId?: string;
  synthetic: boolean;
  createdAt: string;
  status: RequestorTaskStatus;
  itemCount: number;
  maximumUsd: string;
  chargedUsd?: string;
}

export interface Page<T> { items: T[]; next?: number | null }
export interface Quote {
  quoteId?: string;
  expiresAtUtc?: string;
  rateVersion: string;
  unit: string;
  profile: string;
  maximumUsd: string;
  units: number;
  outputUnits: number;
}

export type RunInputs = Record<string, unknown>;
export interface ModelRequest {
  definition: TemplateDefinition;
  name?: string;
  taskId: string;
  run: { inputs?: RunInputs; items?: RunInputs[]; quoteId?: string; max_cost_usd?: number };
}
