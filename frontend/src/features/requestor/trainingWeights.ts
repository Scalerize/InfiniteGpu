import type { CapturedSgd, PreparedTraining } from "../../shared/services/DesktopBridge.ts";
import type { OnnxDraft, RequestDraft } from "./requestDraft.ts";
import { moduleCheckpoint, validHubSelector } from "./hubSelector.ts";

type Settings = NonNullable<OnnxDraft["trainingSource"]>;

export const weightNames = (value?: string) => value?.split(/\r?\n/).map(x => x.trim()).filter(Boolean) ?? [];

function validBase(value: string, requirePin: boolean) {
  const [selector, revision, ...extra] = value.split("@");
  return !extra.length && validHubSelector(selector) &&
    (revision === undefined ? !requirePin : /^[0-9a-f]{40}$/i.test(revision));
}

export function frozenSourceError(settings: Settings, capacityGiB: number) {
  if (settings.module && settings.checkpoint !== undefined && !moduleCheckpoint(settings.checkpoint))
    return "Enter the full Hugging Face path to the checkpoint or its index.";
  if (!settings.frozen && settings.checkpoint === undefined) return;
  if (!(capacityGiB > 0)) return "External model storage is not available on this server.";
  if (settings.module) return;
  if (settings.frozen === "adapter" && !validBase(settings.baseModel?.trim() ?? "", false))
    return "Enter the base model ID for your LoRA, optionally followed by @ and its commit.";
  if (settings.frozen === "adapter" && settings.adapterScale !== undefined &&
      (!Number(settings.adapterScale) || Math.abs(Number(settings.adapterScale)) > 3.4e38))
    return "Choose a non-zero number for LoRA strength.";
  if (settings.frozen !== "explicit") return;
  const names = weightNames(settings.parameters);
  if (!names.length || names.length > 1023 || names.some(name => name.length > 1024) ||
      names.length !== new Set(names).size)
    return "Enter up to 1,023 different parameter names, one per line.";
}

/** A pinned review is the only way to switch from a small upload to a staged derivative. */
export function reviewedWeights(draft: RequestDraft, prepared: PreparedTraining) {
  const settings = draft.onnx.trainingSource!;
  const { baseModel, frozenBytes, objective } = prepared;
  if (!frozenBytes && !settings.frozen && !baseModel && settings.checkpoint === undefined) return {};
  if (!Number.isSafeInteger(frozenBytes) || !(frozenBytes! > 0) ||
      frozenBytes! > draft.limits.onnx.maxExternalModelGiB * 2 ** 30 || !objective?.parameters?.length ||
      objective.parameters.length > 1023 || new Set(objective.parameters).size !== objective.parameters.length ||
      objective.parameters.some(name => typeof name !== "string" || !name.trim()))
    throw new Error("Could not verify the frozen weights for this model.");
  if (settings.module) {
    const file = moduleCheckpoint(settings.checkpoint);
    const pin = prepared.revision;
    if (!file || baseModel || !pin || !/^[0-9a-f]{40}$/.test(pin) || file.revision && file.revision !== pin)
      throw new Error("The selected checkpoint changed. Review it again.");
    return { checkpoint: file.model + "/" + file.file + "@" + pin, frozen: "explicit", split: settings.split ?? "layers" } as const;
  }
  if (settings.frozen === "adapter") {
    const requested = settings.baseModel?.trim();
    if (!requested || !baseModel || !validBase(baseModel, true) ||
        (requested.includes("@") ? requested !== baseModel : requested !== baseModel.split("@")[0]))
      throw new Error("The selected adapter and its base do not match.");
  } else if (baseModel) throw new Error("Unexpected adapter base.");
  if (settings.frozen === "explicit") {
    const names = new Set(weightNames(settings.parameters));
    if (names.size !== objective.parameters.length || objective.parameters.some(name => !names.has(name)))
      throw new Error("The selected parameter names changed during preparation.");
  }
  return { frozen: settings.frozen ?? "automatic", baseModel, split: settings.split ?? "layers" } as const;
}

export function matchesWeights(draft: RequestDraft, program: CapturedSgd) {
  const settings = draft.onnx.trainingSource;
  const weights = program.weights;
  if (!settings?.frozen) return !weights;
  const source = settings.module ? moduleCheckpoint(settings.checkpoint) : undefined;
  if (settings.module && !source?.revision) return false;
  const [selector, revision] = source ? [source.model, source.revision] : settings.frozen === "adapter"
    ? (settings.baseModel ?? "").split("@") : [draft.language.model.trim(), draft.language.revision];
  return weights?.captured === true && weights.weightBytes === settings.prepared?.frozenBytes &&
    weights.digest === program.programSha256 && weights.revision === revision &&
    weights.repository === selector.split("/").slice(0, 2).join("/") &&
    typeof weights.file === "string" && weights.file.split("/").at(-1) === `capture-${weights.digest}.onnx` &&
    Number.isSafeInteger(weights.graphBytes) && weights.graphBytes > 0 &&
    weights.graphBytes <= Math.min(128, draft.limits.onnx.maxModelMiB) * 2 ** 20;
}
