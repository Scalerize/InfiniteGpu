import { requireCreation } from "../../shared/host";
import { apiRequest } from "../../shared/utils/apiClient";
import type { Activity, IssuedKey, KeyInfo, KeyOptions, ModelSignature, Page, PipelineAdapter, Quote, Template,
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
export function saveTemplate(name: string, definition: TemplateDefinition, keyId?: string, editing?: Template, signal?: AbortSignal, studio = false) {
  if (!editing?.id) requireCreation();
  const endpoint = studio ? "/api/studios" : templates;
  return apiRequest<{ id: string; version: number; revision: number }>(editing ? endpoint + "/" + id(editing.id) : endpoint,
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
  source?: "language" | "pipeline", studio?: boolean, componentPins?: Record<string, string>, adapter?: PipelineAdapter) =>
  apiRequest<ModelSignature>("/api/models/inspect", { method: "POST", signal,
    body: { model, revision, pipeline, source, studio: studio || undefined, componentPins, adapter } });
export const quoteUnits = (profile: string, items: number, signal: AbortSignal, inputTokens?: number, outputTokens?: number) =>
  apiRequest<Quote>("/api/quotes", { method: "POST", signal, body: { profile, items, inputTokens, outputTokens } });
