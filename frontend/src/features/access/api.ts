import { apiRequest } from "../../shared/utils/apiClient";
import type { Activity, IssuedKey, KeyInfo, KeyOptions, ModelRequest, ModelSignature, Page, Quote, Template,
  TemplateDefinition, TemplateDetails } from "./contracts";

const keys = "/api/keys";
const templates = "/api/request-templates";
const id = encodeURIComponent;

export const listKeys = (offset: number, signal: AbortSignal) =>
  apiRequest<Page<KeyInfo>>(`${keys}?offset=${offset}`, { signal });
export const listTemplates = (offset: number, signal: AbortSignal) =>
  apiRequest<Page<Template>>(`${templates}?offset=${offset}`, { signal });
export const listActivity = (offset: number, signal: AbortSignal, template?: string, key?: string) => {
  const params = new URLSearchParams({ offset: String(offset) });
  if (template) params.set("templateId", template);
  if (key) params.set("keyId", key);
  return apiRequest<Page<Activity>>(`/api/api-activity?${params}`, { signal });
};
export const issueKey = (options: KeyOptions | string) => typeof options === "string"
  ? apiRequest<IssuedKey>(`${keys}/${id(options)}/rotate`, { method: "POST" })
  : apiRequest<IssuedKey>(keys, { method: "POST", body: options });
export const revokeKey = ({ key, replacement }: { key: string; replacement?: string }) =>
  apiRequest<{ templates: number }>(`${keys}/${id(key)}/revoke${replacement ? "?replacement=" + id(replacement) : ""}`, { method: "POST" });
export const readTemplate = (template: string, version: number | undefined, signal: AbortSignal) =>
  apiRequest<TemplateDetails>(`${templates}/${id(template)}${version ? "?version=" + version : ""}`, { signal });
export function saveTemplate(name: string, definition: TemplateDefinition, keyId?: string, editing?: Template, signal?: AbortSignal) {
  return apiRequest<{ id: string; version: number; revision: number }>(editing ? `${templates}/${id(editing.id)}` : templates,
    { method: editing ? "PATCH" : "POST", body: { name, definition, keyId, revision: editing?.revision ?? 0 }, signal });
}
export interface PublishChange {
  action: "publish" | "pause" | "archive";
  template: Pick<Template, "id" | "revision">;
  version?: number;
  keyId?: string;
}
export const changeTemplate = ({ action, template, keyId, version }: PublishChange) =>
  apiRequest<{ id: string; revision: number; state: string }>(`${templates}/${id(template.id)}/${action}`,
    { method: "POST", body: { keyId, version, revision: template.revision } });
export const inspectModel = (model: string, revision: string | undefined, pipeline: string | undefined, signal: AbortSignal,
  source?: "language" | "pipeline") =>
  apiRequest<ModelSignature>("/api/models/inspect", { method: "POST", signal, body: { model, revision, pipeline, source } });
export const quoteModel = (body: ModelRequest, signal: AbortSignal) =>
  apiRequest<Quote>("/api/model-runs/quote", { method: "POST", signal, body });
export const quoteUnits = (profile: string, items: number, signal: AbortSignal, inputTokens?: number, outputTokens?: number) =>
  apiRequest<Quote>("/api/quotes", { method: "POST", signal, body: { profile, items, inputTokens, outputTokens } });
export const executeModel = (body: ModelRequest, signal: AbortSignal) =>
  apiRequest<{ taskId: string; status: string }>("/api/model-runs", {
    method: "POST", signal, body, headers: { "Idempotency-Key": body.taskId },
  });
