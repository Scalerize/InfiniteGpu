import type { BatchPart } from "./npyOutputs";

export interface TaskResultFile {
  name: string;
  textDecoder?: import("./textResults").PinnedDecoder | null;
  format: string;
  fileUrl?: string | null;
  payload?: string | null;
  sha256?: string | null;
  numpyParts?: BatchPart[] | null;
  generated?: boolean;
  bytes?: number | null;
}

export interface TaskDownload {
  taskId: string;
  index: number;
  file: TaskResultFile;
}
