import { host } from "../shared/host";
import { useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { detailLink } from "../features/provider/components/ProviderRow";
import { SubtaskList } from "../features/provider/components/SubtaskList";
import { deviceName, useProviderDevices } from "../features/provider/queries/useProviderDevices";
import type { TaskSource } from "../features/provider/types";
import { Message } from "../shared/components/Message";
import { SelectDropdown } from "../shared/components/SelectDropdown";
import { WorkspacePage } from "../shared/components/WorkspacePage";

export function TasksPage() {
  const { devices, local, identified } = useProviderDevices();
  const [params, setParams] = useSearchParams();
  const [source, setSource] = useState<TaskSource>("all");
  const scope = params.get("device") || "all";
  const pcs = devices.data ?? [];
  const mixedDevices = host.mobile || pcs.some(pc => pc.deviceKind === "phone");
  const selected = scope === "this" ? local : pcs.find(pc => pc.id === scope);
  const selection = scope === "all" || scope === "this" ? scope : selected?.isCurrent ? "this" : selected?.id ?? "";
  const options = [
    { value: "all", label: mixedDevices ? "All my devices" : "All my PCs" },
    { value: "this", label: local ? host.currentDevice + " · " + deviceName(local) : host.currentDevice },
    ...pcs.filter(pc => !pc.isCurrent).map(pc => ({
      value: pc.id, label: deviceName(pc) + (pc.connected || pc.personalOnly ? "" : " · Offline"),
    })),
  ];
  const picker = <div className="w-full max-w-60">
    <SelectDropdown ariaLabel="Device" value={selection} placeholder={devices.isPending ? "Loading devices…" : "Select a device"} align="end"
      options={options} onValueChange={value => setParams(value === "all" ? {} : { device: value })}
      triggerClassName="min-w-0 [&>span:first-child]:min-w-0 [&_.text-sm]:truncate [&>span:last-child]:shrink-0"
      contentClassName="max-w-[min(24rem,calc(100vw-24px))] [overflow-wrap:anywhere]" />
  </div>;

  return (
    <WorkspacePage title="Provider Tasks" description="Work performed by your devices, including devices that are now offline." actions={picker}>
      <div className="@container space-y-4">
        {devices.isError && <Message variant="warning" compact>
          Couldn’t refresh your devices.{" "}
          <button type="button" className="font-semibold underline" onClick={() => void devices.refetch()}>Retry</button>
        </Message>}
        {scope !== "all" && !selected && devices.isError ? (
          <Link to="/tasks" className={detailLink}>View tasks on all my {mixedDevices ? "devices" : "PCs"}</Link>
        ) : (
          <SubtaskList key={scope} devices={pcs} source={source} onSourceChange={setSource}
            deviceId={selected?.id} scope={scope} identified={identified} pending={devices.isPending} />
        )}
      </div>
    </WorkspacePage>
  );
}
