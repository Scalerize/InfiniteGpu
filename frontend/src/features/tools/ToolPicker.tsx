import { useState } from "react";
import { SlidersHorizontal, Globe2, FileText, CodeXml, Plug, ChevronRight } from "lucide-react";
import { DialogShell } from "../../shared/components/DialogShell";
import { host } from "../../shared/host";
import type { ToolDefinition } from "../../shared/services/DesktopBridge";
import type { ToolPolicy } from "../access/contracts";
import { iconAction } from "../access/presentation";
import { hintStyle, labelStyle, primaryButton, secondaryButton } from "../requestor/components/request/formStyles";
import { matchesDefinition, toolLabel, useCatalog } from "./catalog";

type Props = {
  selection: ToolDefinition[];
  allowed?: ToolDefinition[];
  onChange: (selection: ToolDefinition[]) => void;
};

export function ToolPicker({ selection, allowed, onChange }: Props) {
  const [draft, setDraft] = useState<ToolDefinition[]>();
  const catalog = useCatalog(!!draft);
  const known = catalog.data?.tools ?? [];
  const options = allowed ?? [...known.map(tool => tool.definition), ...(draft ?? []).filter(item =>
    !known.some(tool => tool.definition.function.name === item.function.name))];
  const toggle = (item: ToolDefinition, checked: boolean) => {
    const others = draft?.filter(d => d.function.name !== item.function.name) ?? [];
    setDraft(checked ? [...others, item] : others);
  };
  return <>
    <button className={allowed ? iconAction : secondaryButton+" inline-flex min-h-9 items-center gap-1.5 !px-3 !py-1.5"}
      type="button" onClick={() => setDraft(selection)} aria-haspopup="dialog" aria-expanded={!!draft}>
      <SlidersHorizontal size={16} aria-hidden />Tools{selection.length ? " ("+selection.length+")" : ""}
      {!allowed && <ChevronRight size={14} aria-hidden />}
    </button>
    {draft && <DialogShell open managedFocus pinnedTitle title={allowed ? "Tools for this message" : "Choose available tools"}
      onDismiss={() => setDraft(undefined)} closeLabel="Close tools"
      contentWrapperClassName="!space-y-4 !p-4 sm:!p-6 [@media(max-height:460px)]:!space-y-1 [@media(max-height:460px)]:!py-2"
      containerClassName="!max-w-lg" overlayClassName="!z-[70]"
      footer={<footer className="flex shrink-0 items-center justify-end gap-2 border-t border-slate-200 px-4 py-3 sm:px-6 dark:border-slate-700">
        <span aria-live="polite" className={hintStyle+" mr-auto"}>{draft.length+" selected"}</span>
        <button type="button" className={secondaryButton} onClick={() => setDraft(undefined)}>Cancel</button>
        <button type="button" className={primaryButton} onClick={() => { onChange(draft); setDraft(undefined); }}>Apply</button>
      </footer>}>
      <p className="text-sm text-slate-600 dark:text-slate-300">{allowed ? "Tools run on "+host.currentDeviceInline+". The model receives their results. Sensitive actions need your approval."
        : "Choose the tools this studio may use. You can turn them on for individual messages."}</p>
      <div className="divide-y divide-slate-200 dark:divide-slate-700">
        {options.map(def => {
          const name = def.function.name;
          const item = known.find(tool => matchesDefinition(tool.definition, def));
          const server = catalog.data?.servers.find(s => s.id === item?.serverId);
          const checked = draft.some(t => matchesDefinition(t,def));
          const Icon = name === "web_search" ? Globe2 : name === "read_page" ? FileText : name === "run_javascript" ? CodeXml : Plug;
          const blocked = !!allowed && (!item || !!item.unavailable);
          const reason = blocked ? (item?.unavailable || "Connect this tool in Settings on this device.") : undefined;
          return <label key={name} className={"flex min-h-12 items-start gap-3 py-3 [@media(max-height:460px)]:py-1 "+(blocked && !checked ? "cursor-not-allowed" : "cursor-pointer")}>
            <Icon aria-hidden size={18} className="mt-0.5 shrink-0 text-indigo-600 dark:text-indigo-400" />
            <span className="min-w-0 flex-1 [overflow-wrap:anywhere]">
              <span className={labelStyle}>{toolLabel(name)}</span>
              <span className={hintStyle+" mt-1 block"}>{reason ?? (server ? server.name+" · " : "")+
                (name === "web_search" ? "Search with your own key. Your provider may charge for each query." :
                 name === "read_page" ? "Read text from a public HTTPS page." :
                 name === "run_javascript" ? "Calculate in isolation, without files or network access." :
                 (def.function.description || "Function provided by the caller"))}</span>
            </span>
            <input type="checkbox" className="mt-1 size-4 accent-indigo-600" checked={checked} disabled={blocked && !checked}
              onChange={event => toggle(def,event.target.checked)} />
          </label>;
        })}
      </div>
      {catalog.isFetching && <p className={hintStyle} role="status">Reading available tools…</p>}
      {!catalog.isFetching && !catalog.data && <p className={hintStyle}>Local tools are unavailable. Check your app version.</p>}
      <p className={hintStyle}>Manage web search keys and MCP servers in Settings.</p>
    </DialogShell>}
  </>;
}

export function StudioTools({ policy, onChange }: {
  policy?: ToolPolicy; onChange: (value: ToolPolicy | undefined) => void;
}) {
  return <section className="space-y-2">
    <ToolPicker selection={policy?.tools ?? []} onChange={tools =>
      onChange(tools.length ? { tools, choice: "auto", parallel: true, version: 1 } : undefined)} />
    {policy && <p className={hintStyle+" [overflow-wrap:anywhere]"}>{policy.tools.map(t => toolLabel(t.function.name)).join(" · ")}</p>}
    <p className={hintStyle}>Tools run on the device sending the message. Each inference has its own cost limit.</p>
  </section>;
}
