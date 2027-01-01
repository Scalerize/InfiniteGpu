import type { ModelField, Template, TemplateDefinition, TemplateDetails } from "../access/contracts";
import { apiRequest } from "../../shared/utils/apiClient";
import type { ToolCall } from "../../shared/services/DesktopBridge";
import { AudioLines, Box, Film, Image, MessagesSquare, Table2 } from "lucide-react";

export type Summary = Pick<Template, "id" | "name" | "state" | "updatedAtUtc" | "revision"> &
  Pick<TemplateDefinition, "pipeline" | "model" | "source"> & { count: number };
export type Thread = { id: string; title: string; version: number; updatedAtUtc: string; busy: boolean };
export type Studio = TemplateDetails & { conversations: Thread[] };
export type Inputs = Record<string, unknown>;
export type Media = { name: string; url: string; format: string };
export type Turn = {
  rootTaskId?: string;
  stepCount?: number;
  totalUsd?: number;
  stopped?: boolean;
  taskId: string;
  requestId: string;
  inputs: Inputs;
  files: Media[];
  createdAt: string;
  status: string;
  contextTrimmed: boolean;
};
export type History = { version: number; definition: TemplateDefinition; turns: Turn[] };
export type Result = {
  toolCalls?: ToolCall[];
  toolError?: string;
  terminal: boolean;
  status: string;
  chargedUsd?: string;
  items: { outputs: Inputs }[];
  usage?: { outputTokens?: number };
};
export type Draft = {
  enabledTools?: string[];
  values: Record<string, string>;
  files: Record<string, File>;
  refs: Inputs;
  previews: Media[];
  requestId: string;
};
export const fresh = (): Draft => ({ values: {}, files: {}, refs: {}, previews: [], requestId: crypto.randomUUID() });
export const keepsSource = (pipeline?: string) =>
  /^(image-to-text|image-text-to-text|visual-question-answering|document-question-answering|video-text-to-text|audio-text-to-text)$/.test(
    pipeline ?? "",
  );

export function restoreInput(turn: Turn, base: Draft, sourceOnly = false): Draft {
  const values: Record<string, string> = Object.create(null);
  const refs: Inputs = Object.create(null);
  for (const [name, value] of Object.entries(turn.inputs)) {
    if (turn.files.some((file) => file.name === name)) refs[name] = value;
    else if (!sourceOnly || name === "word_boxes")
      values[name] = typeof value === "string" ? value : JSON.stringify(value);
  }
  return { ...base, refs, values, previews: turn.files };
}

export const root = "/api/studios";
export const path = (id: string, thread?: string) =>
  root + "/" + encodeURIComponent(id) + (thread ? "/conversations/" + encodeURIComponent(thread) : "");
export const route = (id: string, thread?: string) => "/studio/" + id + (thread ? "/conversations/" + thread : "");
export const post = <T = { id: string }>(url: string, body: unknown, method: "POST" | "PATCH" = "POST") =>
  apiRequest<T>(url, { method, body });
export const finished = (status: string) => ["Completed", "Failed"].includes(status);
export const modelName = (model: Pick<TemplateDefinition, "source" | "model">) =>
  model.source === "onnx" ? "ONNX model" : model.model;
export const modality = (p = "") => {
  if (p.includes("3d")) return Box;
  if (p.includes("video")) return Film;
  if (/audio|speech|voice/.test(p)) return AudioLines;
  if (/image|depth|object|visual|mask/.test(p)) return Image;
  if (/table|tabular|time-series/.test(p)) return Table2;
  return MessagesSquare;
};
export function welcome(p = "", fields: ModelField[]) {
  if (p === "text-to-image") return "What would you like to create?";
  if (p === "text-to-video") return "Describe the video you’d like to make.";
  if (p.includes("document")) return "Add a document and ask a question.";
  if (p === "automatic-speech-recognition") return "Add a recording to transcribe it.";
  if (fields.some((field) => field.kind === "text") && fields.some((field) => field.kind === "image" || field.encodedImage))
    return "Start with text or image.";
  if (/^image|^visual|^object|^depth/.test(p)) return "Start with an image.";
  if (/^audio|^video/.test(p)) return "Add a file to get started.";
  return "How can I help you today?";
}
