import { requireCreation } from "../../shared/host";
import { createLanguage, createTask, generateTaskUploadUrl } from "./api";
import type { CreateTaskRequestBody, GenerateTaskUploadUrlRequest } from "./api";
import { readArtifact, storageUrl } from "./artifacts";
import { buildOnnxRequest } from "./onnxSubmission";
import { uploadTraining } from "./trainingImport";
import { languageRequest } from "./requestDraft";
import type { RequestDraft } from "./requestDraft";
import type { RunTarget } from "./runTarget";
import { validateDraft } from "./requestValidation";
import type { LanguagePlan } from "./types";
import type { DatasetDigest } from "./dataset";
import { trainingBudget, type TrainingReview } from "./trainingQuote";

export async function putFile(destination: RunTarget, file: File, expected: GenerateTaskUploadUrlRequest, signal: AbortSignal) {
  const { uploadUri, blobUri } = await generateTaskUploadUrl(destination, expected, signal);
  const target = storageUrl(uploadUri, import.meta.env.DEV);
  const address = readArtifact(blobUri);
  if (!target || !address || address.taskId !== expected.taskId ||
    address.subtaskId !== expected.subtaskId || address.fileType !== expected.fileType ||
    address.inputName !== expected.inputName || address.fileExtension !== expected.fileExtension)
    throw new Error("The upload destination didn’t match this request. Try again.");

  // Pass the File directly. Large models should never become in-memory strings or byte arrays.
  const response = await fetch(target, {
    method: "PUT",
    headers: { "x-ms-blob-type": "BlockBlob", "Content-Type": "application/octet-stream" },
    credentials: "omit",
    referrerPolicy: "no-referrer",
    redirect: "error",
    body: file,
    signal,
  });
  if (!response.ok) throw new Error("The upload failed. Check your connection and try again.");
  return blobUri;
}

export interface DispatchOptions {
  taskId: string;
  draft: RequestDraft;
  preview?: LanguagePlan;
  digest?: DatasetDigest;
  trainingReview?: TrainingReview;
  uploadedDatasets: Map<string, string>;
  preparedGraphs: WeakMap<RequestDraft, CreateTaskRequestBody>;
  signal: AbortSignal;
  onProgress: (message: string) => void;
}

/** Only retry a lost transport response. A validation or conflict response must reach the user. */
export async function submit<T>(send: () => Promise<T>, signal: AbortSignal) {
  try {
    return await send();
  } catch (reason) {
    signal.throwIfAborted();
    if (!(reason instanceof TypeError)) throw reason;
    return send();
  }
}

export async function dispatchRequest({
  taskId, draft, preview, digest, trainingReview, uploadedDatasets, preparedGraphs, signal, onProgress,
}: DispatchOptions) {
  requireCreation();
  const error = validateDraft(draft);
  if (error) throw new Error(error);
  const training = draft.mode === "training";
  // Check again after large uploads. Refreshing a quote must reuse staged files.
  if (training) trainingBudget(draft, taskId, trainingReview);
  if (draft.source === "language") {
    if (!preview || preview.model !== draft.language.model.trim() ||
        !/^[a-f0-9]{40}$/i.test(preview.revision))
      throw new Error("Go back and refresh the model preview.");
    const request = languageRequest(draft, taskId, preview.revision);
    if (preview.precision) request.precision = preview.precision;
    const file = draft.language.file;
    if (training && file) {
      if (!digest?.sha256) throw new Error("Go back and check the dataset.");
      const fileExtension = request.jsonLines ? "jsonl" : "txt";
      const key = digest.sha256 + "." + fileExtension;
      request.datasetSha256 = digest.sha256;
      request.datasetUrl = uploadedDatasets.get(key);
      if (!request.datasetUrl) {
        onProgress("Uploading dataset…");
        request.datasetUrl = await putFile(draft.target, file, {
          taskId, subtaskId: crypto.randomUUID(), fileType: 1, inputName: "dataset", fileExtension,
        }, signal);
        uploadedDatasets.set(key, request.datasetUrl);
      }
    }
    if (training) Object.assign(request, trainingBudget(draft, taskId, trainingReview));
    onProgress("Creating request…");
    return submit(() => createLanguage(draft.target, request, signal), signal);
  }

  // The draft is immutable. Reuse its exact body and source references on an explicit retry.
  // Only edits and incomplete uploads get a new directory because blob writes are create-only.
  let request = preparedGraphs.get(draft);
  if (!request) {
    const subtaskId = crypto.randomUUID();
    const importing = training && draft.onnx.trainingSource;
    if (importing) onProgress("Uploading prepared training files…");
    const generated = importing ? await uploadTraining(draft, taskId, subtaskId, signal) : undefined;
    request = await buildOnnxRequest(draft, taskId, subtaskId, async (file, address) => {
      signal.throwIfAborted();
      onProgress(`Uploading ${file.name}…`);
      return putFile(draft.target, file, address, signal);
    }, generated);
    preparedGraphs.set(draft, request);
  }
  if (training) {
    if (!request.training) throw new Error("Missing ONNX training settings.");
    request = { ...request, training: { ...request.training, ...trainingBudget(draft, taskId, trainingReview),
      sampleCount: trainingReview?.sampleCount } };
  }
  onProgress("Creating request…");
  return submit(() => createTask(draft.target, request, signal), signal);
}
