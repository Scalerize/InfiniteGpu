import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Globe2, KeyRound, Plug, Plus, Server } from "lucide-react";
import { useAuthStore } from "../auth/stores/authStore";
import { host } from "../../shared/host";
import { configureSearch, manageServer, type LocalServer, type ServerChange } from "../../shared/services/DesktopBridge";
import { hintStyle, inputStyle, labelStyle, primaryButton, secondaryButton, textButton } from "../requestor/components/request/formStyles";
import { Message } from "../../shared/components/Message";
import { catalogKey, useCatalog } from "./catalog";

type Action = ServerChange | { provider: "exa" | "brave" | "remove" };
const providers = { exa: "Exa", brave: "Brave Search" } as const;

export function ToolSettings({ separated }: { separated: boolean }) {
  const account = useAuthStore(state => state.user?.id ?? "");
  const cache = useQueryClient();
  const catalog = useCatalog();
  const [adding, setAdding] = useState(false);
  const [confirm, setConfirm] = useState("");
  const [name, setName] = useState("");
  const [url, setUrl] = useState("");
  const [auth, setAuth] = useState<LocalServer["auth"]>("public");
  const [warning, setWarning] = useState("");
  const [rename, setRename] = useState("");
  const save = useMutation({
    mutationFn: (action: Action) => "provider" in action ? configureSearch(action.provider) : manageServer(action),
    retry: false, gcTime: 0,
    onSuccess: async (data, action) => {
      if (account !== useAuthStore.getState().user?.id) return;
      await cache.cancelQueries({ queryKey: catalogKey(account) });
      cache.setQueryData(catalogKey(account), data);
      setConfirm(""); setWarning("");
      if ("action" in action && (action.action === "add" || action.action === "rename")) {
        setAdding(false); setRename(""); setUrl(""); setName(""); setAuth("public");
      }
    }
  });
  const provider = catalog.data?.searchProvider;
  function submit() {
    setWarning("");
    if (rename) { save.mutate({ action: "rename", serverId: rename, name: name.trim() }); return; }
    try {
      const endpoint = new URL(url.trim());
      if (endpoint.protocol !== "https:" || endpoint.search || endpoint.hash || endpoint.username || endpoint.password)
        throw new Error();
      save.mutate({ action: "add", name: name.trim(), url: endpoint.href, auth });
    } catch { setWarning("Use a public HTTPS address without credentials, parameters or a fragment."); }
  }
  return <section className={(separated ? "mt-5 " : "")+"max-w-4xl rounded-2xl border border-slate-200 bg-white p-5 shadow-sm sm:p-7 dark:border-slate-800 dark:bg-slate-900"}>
    <h2 className="text-lg font-semibold text-slate-900 dark:text-slate-100">Tools on this device</h2>
    <p className="mt-1 text-sm text-slate-600 dark:text-slate-400">Keys stay on {host.currentDeviceInline}. Choose tools for each message in Studio.</p>
    <fieldset disabled={save.isPending || catalog.isPending} className="mt-5 min-w-0 divide-y divide-slate-200 dark:divide-slate-700">
      <div className="flex items-start gap-3 pb-5">
        <Globe2 className="mt-0.5 shrink-0 text-indigo-600 dark:text-indigo-400" size={19} aria-hidden />
        <div className="min-w-0 flex-1 space-y-3">
          <div><h3 className={labelStyle}>Web search</h3>
            <p className={hintStyle + " mt-1"}>Use your own API key. The search provider receives the query and may charge your account.</p></div>
          <div className="flex flex-wrap gap-2">
            {(["exa", "brave"] as const).map(key => <button key={key} type="button" className={secondaryButton + " inline-flex items-center justify-center gap-2 max-sm:w-full"}
              onClick={() => {setConfirm(""); save.mutate({ provider: key });}}>
              <KeyRound size={15} aria-hidden />{provider === key ? "Replace" : "Set"} {providers[key]} key
            </button>)}
          </div>
          <div className={hintStyle + " flex flex-wrap items-center gap-3"} role="status">
            {provider ? <><span className="font-medium text-emerald-700 dark:text-emerald-300">{providers[provider]} connected</span>
              <button type="button" className={textButton} onClick={() => confirm === "key" ? save.mutate({ provider: "remove" }) : setConfirm("key")}>
                {confirm === "key" ? "Confirm removal" : "Remove key"}</button></> :
              "Search is off. Choose a provider to enter your key securely."}
          </div>
        </div>
      </div>
      <div className="flex items-start gap-3 pt-5">
        <Plug className="mt-0.5 shrink-0 text-indigo-600 dark:text-indigo-400" size={19} aria-hidden />
        <div className="min-w-0 flex-1 space-y-3">
          <h3 className={labelStyle}>MCP servers</h3>
          {!catalog.data?.servers.length && <p className={hintStyle}>Connect a trusted server to add its tools to Studio.</p>}
          {catalog.data?.servers.map(server => <div key={server.id} className="space-y-2 border-b border-slate-100 pb-3 dark:border-slate-800">
            <div className="flex flex-wrap items-center gap-2 text-sm"><Server size={15} aria-hidden />
              <span className="min-w-0 font-medium [overflow-wrap:anywhere]">{server.name}</span>
              <span className={hintStyle}>{server.status} · {catalog.data.tools.filter(t => t.serverId === server.id).length} tools</span>
            </div>
            <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
              {(["refresh", server.status === "disconnected" ? "connect" : "disconnect", "rename", "remove"] as const)
                .map(action => <button type="button" key={action} className={textButton} onClick={() => {
                  if (action === "rename") { setRename(server.id); setAdding(true); setName(server.name); }
                  else if (action === "remove" && confirm !== server.id) setConfirm(server.id);
                  else save.mutate({ action, serverId: server.id });
                }}>{action === "remove" && confirm === server.id ? "Confirm removal" : action[0].toUpperCase()+action.slice(1)}</button>)}
            </div>
          </div>)}
          {adding ? <div className="space-y-3">
            <label className={labelStyle + " block"}>Server name<input className={inputStyle + " mt-1"} autoComplete="off" maxLength={64}
              value={name} onChange={event => setName(event.target.value)} /></label>
            {!rename && <>
              <label className={labelStyle + " block"}>Server address<input type="url" className={inputStyle + " mt-1"} autoComplete="off"
                placeholder="https://example.com/mcp" value={url} onChange={event => { setUrl(event.target.value); setWarning(""); }} /></label>
              <p className={hintStyle}>Do not include a key in the URL. The app handles sign-in separately.</p>
              <label className={labelStyle + " block"}>Sign-in<select className={inputStyle + " mt-1"} value={auth}
                onChange={event => setAuth(event.target.value as LocalServer["auth"])}>
                <option value="public">Public server</option><option value="key">Access token</option><option value="oauth">OAuth</option>
              </select></label>
            </>}
            <div className="flex gap-2"><button type="button" className={primaryButton} disabled={!name.trim() || (!rename && !url.trim())}
              onClick={submit}>{rename ? "Save name" : "Connect"}</button>
              <button type="button" className={secondaryButton} onClick={() => {
                setAdding(false); setRename(""); setName(""); setUrl(""); setWarning(""); save.reset();
              }}>Cancel</button></div>
          </div> : <button type="button" className={secondaryButton+" inline-flex items-center gap-1"}
            onClick={() => setAdding(true)}><Plus size={16} aria-hidden />Add server</button>}
        </div>
      </div>
    </fieldset>
    {(save.isPending || catalog.isPending) && <p className={hintStyle+" mt-3"} role="status">{save.isPending ? "Waiting for the app…" : "Loading tools…"}</p>}
    {(save.isError || warning || catalog.isError) && <Message variant="warning">
      {warning || (catalog.isError ? "Unable to load tools. Check the app connection." : "Could not save this connection. Check your credentials and try again.")}
      {catalog.isError && <button className={textButton+" ml-2"} onClick={() => void catalog.refetch()}>Try again</button>}
    </Message>}
  </section>;
}
