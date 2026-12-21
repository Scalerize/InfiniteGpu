import { apiRequest } from "../../shared/utils/apiClient";
import { readArtifact, storageUrl } from "./artifacts";

/** Only the authenticated API may resolve a reference. Storage receives a short-lived URL. */
export async function resolveArtifact(reference: string, signal?: AbortSignal) {
  const source = readArtifact(reference)
    ? (await apiRequest<{ downloadUrl: string }>(reference, { headers: { Accept: "application/json" }, signal })).downloadUrl
    : reference;
  const url = storageUrl(source, import.meta.env.DEV);
  if (!url) throw new Error("Unrecognized artifact location.");
  return url;
}
