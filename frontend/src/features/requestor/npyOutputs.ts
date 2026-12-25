import { readArtifact } from "./artifacts.ts";

export interface BatchPart {
  reference: string;
  sha256: string;
}

/** The task supplies input order. Validate the download references without inspecting subtask history. */
export function verifyParts(taskId: string, name: string, parts: BatchPart[]) {
  const seen = new Set<string>();
  if (parts.length < 2) throw new Error("Missing microbatches.");
  for (const part of parts) {
    const file = readArtifact(part.reference);
    if (!file || file.taskId !== taskId || file.fileType !== 2 || file.fileExtension !== "npy" ||
      file.inputName !== name || !/^[a-f0-9]{64}$/i.test(part.sha256) || seen.has(part.reference))
      throw new Error("Invalid microbatch reference.");
    seen.add(part.reference);
  }
}
