import { host } from "../../../shared/host";
import { useState } from "react";
import { Pause, Play } from "lucide-react";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { primaryButton, secondaryButton } from "../../requestor/components/request/formStyles";
import type { useSharing } from "../queries/useSharing";
import { SharingDialog } from "./SharingDialog";

interface Props {
  sharing: ReturnType<typeof useSharing>;
  dashboard?: boolean;
}

export function SharingControls({ sharing, dashboard = false }: Props) {
  const { status, notice, retry, checking, change } = sharing;
  const [dialog, setDialog] = useState<"edit" | "start">();
  if (host.mobile && !sharing.available) return null;
  if (!status || !status.signedIn) {
    if (dashboard && !retry) return null;
    return <div className="flex flex-wrap items-center gap-3">
      {!dashboard && <LoadingText>{notice}</LoadingText>}
      {retry && <button type="button" disabled={checking} onClick={() => void retry()}
        className={dashboard ? "rounded-lg border border-white/40 px-3 py-2 text-sm text-white hover:bg-white/10" : secondaryButton}>
        {checking ? "Checking…" : "Try again"}
      </button>}
    </div>;
  }
  const busy = change.isPending || !status.configured;
  const open = (mode: "edit" | "start") => { change.reset(); setDialog(mode); };
  const enabled = status.enabled;
  const toggle = () => {
    const { generation, ramGiB, cacheGiB, threads, direct, accelerators, minimumGrossHourly } = status;
    if (enabled) return change.mutate({ enabled: false, generation });
    if (status.firstSetup !== false) return open("start");
    change.mutate({
      enabled: true, generation,
      preferences: { ramGiB, cacheGiB, threads, direct, accelerators, minimumGrossHourly },
    });
  };
  return <div className="flex flex-col gap-2">
    <div className="flex flex-wrap items-center gap-2">
      <button type="button" disabled={busy} onClick={toggle}
        className={`inline-flex items-center justify-center gap-2 text-nowrap ${dashboard
          ? "rounded-lg bg-white px-4 py-2 text-sm font-semibold text-indigo-700 shadow-sm hover:bg-indigo-50 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-white disabled:opacity-70"
          : enabled ? secondaryButton : primaryButton}`}>
        {enabled ? <Pause size={15} /> : <Play size={15} />}
        {!status.configured ? "Reconnecting…" : change.isPending ? "Please wait…" : enabled
          ? host.mobile ? "Stop sharing" : "Pause sharing" : "Share " + host.currentDeviceInline}
      </button>
      {!dashboard && <button type="button" disabled={busy} onClick={() => open("edit")}
        aria-label="Edit sharing limits" className={secondaryButton}>Edit limits</button>}
    </div>
    {!dialog && change.isError && <Message variant="danger" compact>Could not change sharing. Check your connection and try again.</Message>}
    {dialog && <SharingDialog status={status} edit={dialog === "edit"} saving={change.isPending} failed={change.isError}
      onDismiss={() => { setDialog(undefined); change.reset(); }}
      onApply={preferences => change.mutate({
        generation: status.generation, enabled: dialog === "start" || enabled, preferences,
      }, { onSuccess: () => setDialog(undefined) })} />}
  </div>;
}
