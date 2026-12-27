import type { ModelSignature, PipelineAdapter } from "../access/contracts.ts";
import { validHubSelector } from "./hubSelector.ts";

export interface LayoutDraft {
  files: string[];
  file: string;
  prefix: string;
  scaling: "" | "baked" | "layers" | "global";
  alpha: string;
  projections: string;
}

export interface AdapterDraft { baseModel: string; scale: string; layout?: LayoutDraft }

export function newLayout(files: string[]): LayoutDraft {
  return { files, file: files.length === 1 ? files[0] : "", prefix: "", scaling: "", alpha: "", projections: "" };
}

const layer = (value: unknown) => typeof value === "string" && value.length <= 1024 &&
  value.split(".").every(segment => /^[\w-]+$/.test(segment));

function mapping(text: string) {
  if (!text.trim()) return undefined;
  if (text.length > 1 << 20) return null;
  try {
    const projections = JSON.parse(text);
    if (!Array.isArray(projections) || !projections.length || projections.length > 4096 ||
      !projections.every(p => p && layer(p.source) && Array.isArray(p.targets) &&
        p.targets.length > 0 && p.targets.length <= 64 && p.targets.every(layer) &&
        Object.keys(p).every(k => ["source", "targets", "chunks", "reshape", "transpose"].includes(k)) &&
        [p.chunks, p.transpose, p.reshape].every(v => v === undefined ||
          Array.isArray(v) && v.length <= 64 && v.every(Number.isSafeInteger)))) return null;
    return projections as object[];
  } catch {
    return null;
  }
}

export function layoutError(layout: LayoutDraft) {
  if (!layout.files.includes(layout.file)) return "Choose the adapter file.";
  if (!layout.scaling) return "Choose the scaling rule specified by the adapter author.";
  if (layout.scaling === "global" && !(Number(layout.alpha) > 0 && Number(layout.alpha) <= 3.4e38))
    return "Enter the positive alpha specified by the adapter author.";
  const prefix = layout.prefix.trim();
  if (prefix.length > 256 || prefix && (!prefix.endsWith(".") || !layer(prefix.slice(0, -1))))
    return "Enter the exact layer prefix ending with a dot, or leave it blank.";
  if (mapping(layout.projections) === null) return "The layer mapping must be a JSON list of source and target layers.";
}

export function encodeLayout(layout?: LayoutDraft) {
  if (!layout) return;
  const error = layoutError(layout);
  if (error) throw new Error(error);
  return {
    file: layout.file, prefix: layout.prefix.trim(),
    scaling: layout.scaling === "baked" ? "baked" as const : "alphaOverRank" as const,
    ...(layout.scaling === "global" && { alpha: Number(layout.alpha) }),
    ...(layout.projections.trim() && { projections: mapping(layout.projections) }),
  };
}

/** A folder and its selected checkpoint have distinct identities in the cache. */
export function pipelineBasis(value: string) {
  const [path, revision = "", extra] = value.trim().split("@");
  if (extra != null || !validHubSelector(path) || path.length > 384 ||
      value.includes("@") && !/^[a-f0-9]{40}$/i.test(revision)) return;
  const suffix = revision ? "@" + revision.toLowerCase() : "";
  const split = path.lastIndexOf("/");
  const file = path.slice(split + 1);
  if (split > path.indexOf("/") && /\.(?:safetensors|gguf|ckpt|pt|pth|bin|msgpack|h5)(?:\.index\.json)?$/i.test(file)) {
    if (!(/^.+\.gguf$/i.test(file) || /^.+\.safetensors$/.test(file) && !/-\d+-of-\d+\.safetensors$/.test(file))) return;
    return { basis: path.slice(0, split) + suffix, basisFile: file, version: 2 as const };
  }
  return { basis: path + suffix, version: 1 as const };
}

export function pipelineAdapter(draft?: AdapterDraft): PipelineAdapter | undefined {
  if (!draft) return;
  const layout = encodeLayout(draft.layout);
  if (!layout || layout.prefix || layout.projections) throw new Error("Choose an adapter file and automatic layer matching.");
  const selection = pipelineBasis(draft.baseModel);
  if (!selection) throw new Error("Choose a base model, folder or complete checkpoint.");
  return { ...selection, file: layout.file, scaling: layout.scaling,
    ...(layout.alpha != null && { alpha: layout.alpha }), scale: Number(draft.scale) };
}

export function adapterDraft(value: PipelineAdapter, files = [value.file]): AdapterDraft {
  const [path, revision] = value.basis.split("@");
  const baseModel = path + (value.basisFile ? "/" + value.basisFile : "") + (revision ? "@" + revision : "");
  return { baseModel, scale: String(value.scale), layout: {
    ...newLayout(files), file: value.file, alpha: value.alpha == null ? "" : String(value.alpha),
    scaling: value.scaling === "baked" ? "baked" : value.alpha == null ? "layers" : "global",
  } };
}

/** A response must bind exactly the chosen file and coefficient to a specific base commit. */
export function inspectedAdapter(value: AdapterDraft | undefined, signature: ModelSignature) {
  const request = pipelineAdapter(value);
  const adapter = signature.adapter;
  if (!request && !adapter) return;
  const [id, revision, extra] = adapter?.basis?.split("@") ?? [];
  if (!request || !adapter || signature.source !== "pipeline" || !id || !validHubSelector(id) || extra != null ||
      !revision || !/^[a-f\d]{40}$/.test(revision) || request.basis !== id && request.basis !== adapter.basis ||
      adapter.version !== request.version || request.basisFile !== adapter.basisFile ||
      request.file !== adapter.file || request.scaling !== adapter.scaling ||
      (request.alpha ?? null) !== (adapter.alpha ?? null) || request.scale !== adapter.scale ||
      signature.componentPins?.[id] !== id.split("/").slice(0, 2).join("/") + "@" + revision)
    throw new Error("The confirmed base or adapter changed. Select the model again.");
  return adapterDraft(adapter, value?.layout?.files);
}
