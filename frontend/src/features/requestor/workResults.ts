import { languageModel, readArtifact } from "./artifacts.ts";
import { hasFinished } from "./taskStatus.ts";
import type { AdapterSource, OutputArtifactDto, RequestorTaskDto, SubtaskDto } from "./types.ts";
import { RequestorTaskType } from "./types.ts";

export function workLabel(work: SubtaskDto) {
  const spec = work.executionSpec;
  const stage = spec?.language;
  if (stage) {
    const layers = stage.layerCount === 1 ? `Layer ${stage.firstLayer + 1}` :
      `Layers ${stage.firstLayer + 1}–${stage.firstLayer + stage.layerCount}`;
    return { title: `Device ${stage.index + 1} of ${stage.count}`, detail: layers };
  }
  if (spec?.runMode === "compile") return { title: "Graph compilation", detail: "Planning stages" };
  const round = spec?.trainingRound;
  const shard = spec?.shard;
  if (round) {
    const title = spec?.runMode === "training-aggregate" ? "Synchronize weights" :
      shard ? `Worker ${shard.index + 1} of ${shard.count}` : "Training";
    const end = round.epochOffset + round.epochCount;
    const epochs = round.epochCount === 1 ? `Epoch ${end}` : `Epochs ${round.epochOffset + 1}–${end}`;
    return { title, detail: `Round ${round.index + 1} · ${epochs} of ${round.totalEpochs}` };
  }
  const plan = /^[a-f0-9]{32}:(\d+):(\d+)$/i.exec(work.partition?.partitionKey ?? "");
  if (plan) {
    const title = `Stage ${Number(plan[1]) + 1}`;
    const transfer = work.outputArtifacts.some(item => item.fileFormat === "igt");
    const step = work.partition?.isTerminal ? "Final output" : transfer ? "IGT transfer" : "Intermediate output";
    const detail = shard && shard.count > 1 ? `Microbatch ${shard.index + 1} of ${shard.count} · ${step}` : step;
    return { title, detail };
  }
  return { title: work.taskType === RequestorTaskType.Train ? "Training" : "Inference", detail: "" };
}

export function visibleOutputs(work: SubtaskDto) {
  const spec = work.executionSpec;
  if (work.status !== "Completed" || spec?.runMode === "compile") return [];
  return work.outputArtifacts.filter(output => {
    // Internal activations are never a user download, including older storage-backed runs.
    if (output.payloadType === "Binary" && !output.fileUrl && output.payload == null) return false;
    const url = output.fileUrl ?? "";
    const extension = readArtifact(url)?.fileExtension.toLowerCase();
    const format = output.fileFormat?.trim().toLowerCase().replace(/^\./, "");
    if (format === "igpa" || extension === "igpa" || /\.igpa$/i.test(output.tensorName) ||
        /(?:\.igpa(?:[?#]|$)|[?&]fileExtension=igpa(?:[&#]|$))/i.test(url)) return false;
    // Each LoRA stage owns a different part of the adapter, including nonterminal stages.
    if (spec?.language) return (output.tensorName === "adapter" && !!output.fileUrl) ||
      ((output.tensorName === "text" || output.tensorName === "texts") && output.payload != null);
    if (work.partition?.isTerminal === false) return false;
    const encoding = output.training?.encoding;
    if (encoding && encoding !== "ort-checkpoint") return false;
    if (spec?.trainingRound && (!spec.trainingRound.isFinal || spec.runMode !== "training-aggregate")) return false;
    const ext = format || extension;
    return ext !== "igt" && ext !== "trainable-f32-v1" && ext !== "global-f32-v1";
  });
}

export function outputLabel(artifact: OutputArtifactDto, work: SubtaskDto) {
  const stage = work.executionSpec?.language;
  if (stage && artifact.tensorName === "adapter") return `Adapter ${stage.index + 1} of ${stage.count}`;
  if (artifact.training || artifact.tensorName === "updated_weights") return "Download checkpoint";
  const format = artifact.fileFormat || readArtifact(artifact.fileUrl ?? "")?.fileExtension;
  return format ? `${artifact.tensorName}.${format}` : artifact.tensorName;
}

export function adapterSource(task: RequestorTaskDto, rows: SubtaskDto[]): AdapterSource | undefined {
  const model = languageModel(task.modelUrl);
  const stage = rows[0]?.executionSpec?.language;
  if (!model || !stage || stage.adapterRank < 1 || task.type !== RequestorTaskType.Train ||
    task.status !== "Completed" || stage.count !== rows.length) return;
  const seen = new Set<number>();
  for (const work of rows) {
    const part = work.executionSpec?.language;
    if (work.taskId !== task.id || !part || part.model !== model.model || part.revision !== model.revision ||
      part.count !== stage.count || !Number.isInteger(part.index) || part.index < 0 || part.index >= stage.count ||
      seen.has(part.index) || part.adapterRank !== stage.adapterRank ||
      !visibleOutputs(work).some(output => output.tensorName === "adapter")) return;
    seen.add(part.index);
  }
  return { ...model, taskId: task.id, name: task.name?.trim() || model.model, rank: stage.adapterRank };
}

export function languageReport(work: SubtaskDto) {
  if (!work.executionSpec?.language) return;
  const payload = work.outputArtifacts.find(output => output.tensorName === "stage")?.payload;
  if (!payload || payload.length > 16384) return;
  try {
    const data: unknown = JSON.parse(payload);
    if (!data || typeof data !== "object") return;
    const number = (key: string) => {
      const field = (data as Record<string, unknown>)[key];
      return typeof field === "number" && Number.isFinite(field) && field >= 0 ? field : undefined;
    };
    return {
      version: number("version"), loss: number("loss"), initialLoss: number("initialLoss"),
      sentBytes: number("sentBytes"), receivedBytes: number("receivedBytes"),
      directLinks: number("directLinks"), tokenCount: number("tokenCount"),
    };
  } catch {
    return;
  }
}

export function livePercent(task: RequestorTaskDto, latest?: number) {
  if (task.status === "Completed") return 100;
  const committed = task.completionPercent ?? 0;
  return hasFinished(task.status) ? committed : Math.min(99, Math.max(committed, latest ?? 0));
}
