import { suspensionNotices } from "../shared/services/DesktopBridge";
import { host } from "../shared/host";
import { useSharing } from "../features/provider/queries/useSharing";
import { SharingControls } from "../features/provider/components/SharingControls";
import { WorkspacePage } from "../shared/components/WorkspacePage";
import { DeleteAccountRequest } from "../features/auth/DeleteAccountRequest";
import { ToolSettings } from "../features/tools/ToolSettings";

export function SettingsPage() {
  const sharing = useSharing();
  const { status } = sharing;
  const tools = host.acceptsMethod("tools:list");
  return <WorkspacePage title="Settings" description={tools
    ? (sharing.visible ? "Manage resource sharing, tools and your account." : "Manage tools and your account.") : sharing.visible
    ? `Manage resources and earning preferences for ${host.currentDeviceInline}.` : "Manage your account."}>
    {sharing.visible && <section className="max-w-4xl rounded-2xl border border-slate-200 bg-white p-5 shadow-sm sm:p-7 dark:border-slate-800 dark:bg-slate-900">
      <header className="flex flex-wrap items-center justify-between gap-4">
        <div>
          <div className="flex flex-wrap items-center gap-3">
            <h2 className="text-lg font-semibold text-slate-900 dark:text-slate-100">Resource sharing</h2>
            {status && <span className={`rounded-full px-2.5 py-1 text-xs font-medium ${status.enabled
              ? "bg-emerald-100 text-emerald-800 dark:bg-emerald-900/50 dark:text-emerald-300"
              : "bg-slate-100 text-slate-600 dark:bg-slate-800 dark:text-slate-300"}`}>{status.enabled
                ? status.suspensionReason ? "Paused" : status.connected ? "Connected" : "Connecting" : "Off"}</span>}
          </div>
          <p className="mt-1 text-sm text-slate-600 dark:text-slate-400">{host.mobile && !sharing.available ? sharing.notice : status?.suspensionReason ? suspensionNotices[status.suspensionReason] : status?.enabled
            ? "Sharing resumes on " + host.currentDeviceInline + " when you sign back in." : "Share spare capacity to earn money on completed jobs."}</p>
        </div>
        <SharingControls sharing={sharing} />
      </header>
      {status?.configured && <>
        <dl className="mt-6 grid grid-cols-2 gap-6 border-y border-slate-100 py-5 sm:grid-cols-3 dark:border-slate-800">
          {[
            ["RAM", `${status.ramGiB} GiB`], ["Disk cache", `${status.cacheGiB} GiB`], ["CPU threads", status.threads],
            ["Accelerators", status.accelerators ? "When available" : "Off"],
            ["Direct connections", status.direct ? "Allowed" : "Off"],
            ["Minimum reference rate", status.minimumGrossHourly ? `$${status.minimumGrossHourly}/h` : "All offers"],
          ].map(([label, value]) => <div key={label}>
            <dt className="text-xs font-medium text-slate-500 dark:text-slate-400">{label}</dt>
            <dd className="mt-1 text-sm font-semibold text-slate-900 sm:text-base dark:text-slate-100">{value}</dd>
          </div>)}
        </dl>
        <p className="mt-5 text-sm text-slate-600 dark:text-slate-400">
          {host.mobile ? "Sharing resumes automatically when your phone is idle, charging and on Wi-Fi. Stop sharing to keep it off."
            : "Limits adjust to free memory and disk space. Signing out stops work. Pause sharing to keep it off between sessions."}
        </p>
      </>}
    </section>}
    {tools && <ToolSettings separated={sharing.visible} />}
    <DeleteAccountRequest />
  </WorkspacePage>;
}
