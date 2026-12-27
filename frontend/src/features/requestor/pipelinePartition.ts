import type { ModelSignature, Quote } from "../access/contracts.ts";
import type { RequestDraft } from "./requestDraft.ts";
import type { Partitioning } from "./types.ts";

export function supportsGuidance(signature: ModelSignature) {
  return signature.source === "pipeline" && signature.distributed === true && signature.supportsGuidancePair === true;
}

export function inspectedGuidance(inference: RequestDraft["inference"], next: ModelSignature) {
  const prior = inference.signature ?? inference.savedDefinition;
  if (supportsGuidance(next) && prior?.model === next.model && prior.revision === next.revision &&
      prior.pipeline === next.pipeline) return inference.guidance;
}

export function pipelinePartition(draft: RequestDraft, signature: ModelSignature): Partitioning | undefined {
  if (signature.source !== "pipeline" || !signature.distributed) return;
  const { savedDefinition: saved, guidance } = draft.inference;
  const prior = saved?.model === signature.model && saved.revision === signature.revision &&
    saved.pipeline === signature.pipeline && saved.partitioning?.enabled ? saved.partitioning : undefined;
  const mode = supportsGuidance(signature) ? guidance : undefined;
  if (!mode && (!prior || (prior.guidance && !prior.targetStageMemoryBytes &&
      !prior.tensorParallel && !prior.warmReplicaCount && prior.microBatchCount === 1))) return;
  return {
    enabled: true, targetStageMemoryBytes: prior?.targetStageMemoryBytes ?? 0,
    requestedStageCount: Number(draft.language.workerCount), microBatchCount: prior?.microBatchCount ?? 1,
    ...(prior?.tensorParallel && { tensorParallel: true }),
    ...(prior?.warmReplicaCount && { warmReplicaCount: prior.warmReplicaCount }),
    ...(mode && { guidance: mode }),
  };
}

export function validateGuidance(mode: Partitioning["guidance"], result: Quote["guidance"]) {
  if (!mode) return;
  if (!result || ![result.pairedStages, result.payloadBytes, result.duplicatedWeightBytes]
    .every(value => Number.isSafeInteger(value) && value >= 0))
    throw new Error("The quote doesn’t confirm how prompt guidance will run. Review your settings.");
  if (!result.pairedStages && (mode === 2 || !result.diagnostic))
    throw new Error("A pair of compatible PCs is unavailable. Try again or allow one PC per step.");
}
