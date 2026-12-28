import { useQuery, useQueryClient } from "@tanstack/react-query";
import { host } from "../../../shared/host";
import { DesktopBridge } from "../../../shared/services/DesktopBridge";
import { desktopImport } from "../importGraph";
import { requestKeys } from "../queries/pages";
import type { TaskResultFile } from "../taskResults";
import { textResult } from "../textResults";
import { Payload } from "./Payload";
import { hintStyle, textButton } from "./request/formStyles";

interface Props {
  taskId: string;
  owner: string;
  file: TaskResultFile;
  files: TaskResultFile[];
}

export function GeneratedText({ taskId, owner, file, files }: Props) {
  const request = textResult(file, files);
  const client = useQueryClient();
  const queryKey = [...requestKeys.account(owner), taskId, "text", file.name, request?.source.digest];
  const decoded = useQuery({
    queryKey,
    enabled: false,
    queryFn: async ({ signal }) => {
      if (!request) throw new Error("Missing token IDs.");
      const result = await desktopImport<{ text: string }>("runtime:decodeText",
        { taskId, ...request }, signal);
      if (typeof result.text !== "string" || result.text.length > 131072) throw new Error("Invalid text.");
      return result.text;
    },
    staleTime: Infinity,
    gcTime: 30_000,
    retry: false,
  });
  if (!request) return null;
  if (!DesktopBridge.isAvailable()) return <p className={hintStyle}>Open these results in the desktop app to read the generated text.</p>;
  if (host.mobile && !host.acceptsMethod("runtime:decodeText"))
    return <p className={hintStyle}>Download the token IDs to read the result on a compatible device.</p>;
  if (decoded.isSuccess) return <Payload label="Generated text" text={decoded.data} expanded />;
  if (decoded.isFetching) return <div className="flex flex-wrap items-center gap-2">
    <p role="status" className={hintStyle}>Reading text with the model’s vocabulary…</p>
    <button className={textButton} type="button" onClick={() => void client.cancelQueries({ queryKey, exact: true })}>Cancel</button>
  </div>;
  return <div className="space-y-1">
    <button type="button" className={textButton} onClick={() => void decoded.refetch()}>
      {decoded.isError ? "Try reading text again" : "Read generated text"}
    </button>
    <p className={hintStyle} role={decoded.isError ? "status" : undefined}>{decoded.isError ?
      host.currentDevice + " couldn’t decode the text. You can still download the token IDs." :
      host.currentDevice + " downloads the matching vocabulary and reads the tokens locally."}</p>
  </div>;
}
