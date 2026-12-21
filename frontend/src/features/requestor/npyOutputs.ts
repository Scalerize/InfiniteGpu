import { readArtifact } from "./artifacts.ts";
import type { OutputArtifactDto, SubtaskDto } from "./types.ts";

export interface BatchOutput {
  taskId: string;
  stageKey: string;
  name: string;
  count: number;
}

export interface BatchPart {
  reference: string;
  sha256: string;
}

function terminalStep(row: SubtaskDto) {
  const { partition, executionSpec: spec } = row;
  const shard = spec?.shard;
  if (row.status !== "Completed" || !partition?.isTerminal || spec?.runMode !== "inference" ||
    !shard || !Number.isInteger(shard.count) || shard.count < 2 || shard.count > 1024 ||
    !Number.isInteger(shard.index) || shard.index < 0 || shard.index >= shard.count) return;
  const match = /^([a-f0-9]{32}:\d{1,3}):(\d{1,4})$/i.exec(partition.partitionKey ?? "");
  if (!match || Number(match[2]) !== shard.index) return;
  return { stageKey: match[1], index: shard.index, count: shard.count };
}

function part(row: SubtaskDto, artifact: OutputArtifactDto): BatchPart | undefined {
  const reference = artifact.fileUrl;
  if (!reference || artifact.payloadType !== "Binary" || artifact.fileFormat !== "npy" ||
    !artifact.sha256 || !/^[a-f0-9]{64}$/i.test(artifact.sha256)) return;
  const file = readArtifact(reference);
  if (file?.taskId !== row.taskId || file.subtaskId !== row.id || file.fileType !== 2 ||
    file.inputName !== artifact.tensorName || file.fileExtension !== "npy") return;
  return { reference, sha256: artifact.sha256 };
}

/** History is newest first. A visible terminal step identifies the final tensor names on every page. */
export function batchOutputs(taskId: string, rows: SubtaskDto[]): BatchOutput[] {
  for (const row of rows) {
    const step = terminalStep(row);
    if (!step || row.taskId !== taskId) continue;
    return row.outputArtifacts.filter(item => part(row, item)).map(item =>
      ({ taskId, stageKey: step.stageKey, name: item.tensorName, count: step.count }));
  }
  return [];
}

/** Only collect more pages when a requester asks to download the combined result. */
export async function collectParts(output: BatchOutput, loaded: SubtaskDto[],
  next: (skip: number) => Promise<SubtaskDto[]>) {
  const parts = new Map<number, BatchPart>();
  const seen = new Set<string>();
  let page = loaded;
  let skip = 0;
  const invalid = () => new Error("Missing or inconsistent microbatches. Refresh the results and try again.");
  while (page.length && skip < 4097) {
    const before = seen.size;
    for (const row of page) {
      if (row.taskId !== output.taskId) throw invalid();
      if (seen.has(row.id)) continue;
      seen.add(row.id);
      const step = terminalStep(row);
      if (!step || step.stageKey !== output.stageKey) continue;
      const artifacts = row.outputArtifacts.filter(a => a.tensorName === output.name);
      const item = artifacts.length === 1 && part(row, artifacts[0]);
      if (step.count !== output.count || parts.has(step.index) || !item) throw invalid();
      parts.set(step.index, item);
    }
    if (parts.size === output.count) return Array.from({ length: output.count }, (_, i) => parts.get(i)!);
    skip += page.length;
    if (seen.size === before || skip >= 4097) break;
    page = await next(skip);
  }
  throw invalid();
}
