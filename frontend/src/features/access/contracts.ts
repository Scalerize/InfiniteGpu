import type { Partitioning, RequestorTaskStatus } from "../requestor/types";
import type { KernelProfile } from "../../shared/kernelProfile.ts";
import type { ToolDefinition } from "../../shared/services/DesktopBridge";

export type ToolPolicy = { tools: ToolDefinition[]; choice: string; parallel: boolean; version: number };

export interface ModelField {
  name: string;
  kind: "json" | "text" | "binary" | "image" | "audio";
  format?: string | null;
  maxBytes?: number;
  optional?: boolean;
  dataType?: string;
  shape?: number[];
  encodedImage?: true;
  fixed?: unknown;
}

interface ModelPlacement {
  supportsTools?: boolean;
  supportsGuidancePair?: true;
}

export interface ModelOperation extends ModelPlacement {
  source: "language" | "pipeline";
  pipeline: string;
  inputs: ModelField[];
  outputs: ModelField[];
  runtime: string;
  distributed: boolean;
}

export interface PipelineAdapter {
  basis: string;
  basisFile?: string;
  file: string;
  scaling: "baked" | "alphaOverRank";
  scale: number;
  alpha?: number | null;
  version: 1 | 2;
}

export interface ModelSignature extends ModelPlacement {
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
  operations?: ModelOperation[];
  componentPins?: Record<string, string>;
  adapter?: PipelineAdapter;
}

export interface TemplateDefinition extends ModelSignature {
  toolPolicy?: ToolPolicy;
  allowTools?: boolean;
  target?: "Network" | "Mixed" | "Personal";
  contextTokens?: number;
  maxNewTokens?: number;
  precision?: string;
  workerCount?: number;
  resources?: {
    ramBytes?: number;
    diskBytes?: number;
    minimumComputeTops?: number;
    minimumNetworkMbps?: number;
    safetyFactor?: number;
    kernelProfile?: KernelProfile;
  };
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
  guidance?: { pairedStages: number; payloadBytes: number; duplicatedWeightBytes: number; diagnostic?: string };
}

export type RunInputs = Record<string, unknown>;
export interface ModelRequest {
  definition: TemplateDefinition;
  name?: string;
  taskId: string;
  run: { inputs?: RunInputs; items?: RunInputs[]; quoteId?: string; max_cost_usd?: number };
}
