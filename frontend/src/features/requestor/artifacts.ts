export interface ArtifactReference {
  taskId: string;
  subtaskId: string;
  fileType: number;
  inputName: string;
  fileExtension: string;
}

const artifactPath = "/api/tasks/artifact?";
const id = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/;
const repository = /^https:\/\/huggingface\.co\/([\w.-]+\/[\w.-]+)\/tree\/([\da-f]{40})(?:#pipeline)?$/i;

function isId(value: string) {
  return id.test(value) && value !== "00000000-0000-0000-0000-000000000000";
}

export function readArtifact(reference: string): ArtifactReference | undefined {
  if (!reference?.startsWith(artifactPath) || reference.length > 2048 || reference.includes("#")) return;
  const query = new URLSearchParams(reference.slice(artifactPath.length));
  if (query.size !== 5) return;
  const taskId = query.get("taskId") ?? "";
  const subtaskId = query.get("subtaskId") ?? "";
  const fileType = query.get("fileType") ?? "";
  const inputName = query.get("inputName") ?? "";
  const fileExtension = query.get("fileExtension") ?? "";
  if (!isId(taskId) || !isId(subtaskId) || !/^[0-4]$/.test(fileType) ||
    !inputName.trim() || inputName.length > 512 || /\p{Cc}/u.test(inputName) ||
    !/^[a-z0-9]{1,16}$/i.test(fileExtension)) return;
  return { taskId, subtaskId, fileType: Number(fileType), inputName, fileExtension };
}

/** A signed Blob URL is used only at the storage boundary, without the API token. */
export function storageUrl(value: string, local = false): URL | undefined {
  if (typeof value !== "string" || !URL.canParse(value)) return;
  const url = new URL(value);
  if (url.username || url.password || url.hash) return;
  // Injected by the packaged WebView before React starts. Isolated builds never address production storage.
  const api = typeof window !== "undefined" ? window.DesktopBridge?.apiOrigin : undefined;
  if (api && /^https:\/\/(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+test$/.test(api)) {
    return url.origin === `https://storage.${new URL(api).hostname}` ? url : undefined;
  }
  if (url.origin === "https://infinitegpu.blob.core.windows.net") return url;
  if (local && (url.origin === "http://127.0.0.1:10000" || url.origin === "http://localhost:10000") &&
    url.pathname.startsWith("/devstoreaccount1/")) return url;
}

export function languageModel(value: string) {
  const match = repository.exec(value);
  if (!match || match[1].split("/").some(part => part === "." || part === "..")) return;
  return { model: match[1], revision: match[2] };
}

export function artifactName(value: string) {
  const model = languageModel(value);
  if (model) return model.model;
  const address = readArtifact(value);
  if (address) return `${address.inputName}.${address.fileExtension}`;
  const blob = storageUrl(value);
  if (blob) {
    try {
      return decodeURIComponent(blob.pathname.split("/").at(-1) || "Model");
    } catch { /* Older filenames may contain malformed escapes. */ }
  }
  return "Model";
}

