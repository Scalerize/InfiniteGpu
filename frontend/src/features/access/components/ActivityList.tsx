import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router-dom";
import { Activity as ActivityIcon, ArrowUpRight, RefreshCw } from "lucide-react";
import { EmptyState } from "../../../shared/components/EmptyState";
import { ListPanel } from "../../../shared/components/ListPanel";
import { PageActions } from "../../../shared/components/PageActions";
import { Message } from "../../../shared/components/Message";
import { LoadingText } from "../../../shared/components/LoadingText";
import { DialogShell } from "../../../shared/components/DialogShell";
import { SelectDropdown } from "../../../shared/components/SelectDropdown";
import { getTask } from "../../requestor/api";
import { SubtasksDialog } from "../../requestor/components/SubtasksDialog";
import { useAuthStore } from "../../auth/stores/authStore";
import { hintStyle, labelStyle, textButton } from "../../requestor/components/request/formStyles";
import type { Activity } from "../contracts";
import { card, keyLabel, money, rowHeading, shortDate } from "../presentation";
import { useActivity, useApiKeys, useTemplates } from "../queries";

function RunDialog({ run, onDismiss }: { run: Activity; onDismiss: () => void }) {
  const account = useAuthStore(state => state.user?.id);
  const task = useQuery({ queryKey: ["requestor", "sources", account, run.taskId],
    queryFn: ({ signal }) => getTask(run.taskId, signal), gcTime: 0, retry: 1,
    refetchInterval: query => ["Failed", "Completed"].includes(query.state.data?.status ?? "") ? false : 5000 });
  if (!task.data) return <DialogShell open managedFocus title="Run details" onDismiss={onDismiss} closeLabel="Close run details">
    {task.isError ? <Message variant="danger">Unable to read this run.</Message> : <LoadingText>Loading run…</LoadingText>}
  </DialogShell>;
  return <SubtasksDialog task={task.data} taskLabel={run.name || run.taskId} onDismiss={onDismiss} onResume={onDismiss} />;
}

export function ActivityList() {
  const keys = useApiKeys();
  const templates = useTemplates();
  const [params, setParams] = useSearchParams();
  const template = params.get("template") || undefined;
  const key = params.get("key") || undefined;
  const runs = useActivity(template, key);
  const [selected, select] = useState<Activity>();
  const filter = (name: string, value: string) => {
    const next = new URLSearchParams(params);
    if (value === "all") next.delete(name);
    else next.set(name, value);
    setParams(next, { replace: true });
  };
  const names = new Map(templates.data?.map(item => [item.id, item.name]));
  const labels = new Map(keys.data?.map(item => [item.id, keyLabel(item)]));
  const options = (values: Map<string, string>, name: string, selected?: string) => {
    if (selected && !values.has(selected)) values.set(selected, selected.slice(0, 8));
    return [{ value: "all", label: name }, ...[...values].map(([value, label]) => ({ value, label }))];
  };
  return <section aria-label="API activity" className="space-y-4">
    <div className="flex items-center justify-between gap-2">
      <h2 className={rowHeading}>API activity</h2>
      <button className={`${textButton} disabled:cursor-wait disabled:text-slate-600 dark:disabled:text-slate-300`}
        disabled={runs.isFetching} onClick={() => void runs.refetch()}>
        <RefreshCw size={14} className={runs.isFetching ? "motion-safe:animate-spin" : ""} /> Refresh
      </button>
    </div>
    <div className="grid gap-3 sm:grid-cols-2">
      <div className="min-w-0 space-y-1">
        <span className={labelStyle}>Template</span>
        <SelectDropdown ariaLabel="Filter by template" value={template ?? "all"} triggerClassName="[&>span]:truncate"
          contentClassName="max-w-[calc(100vw-2rem)] [overflow-wrap:anywhere]"
          options={options(names, "All templates and direct runs", template)} onValueChange={id => filter("template", id)}/>
        <PageActions query={templates} label="templates"/>
      </div>
      <div className="min-w-0 space-y-1">
        <span className={labelStyle}>API key</span>
        <SelectDropdown ariaLabel="Filter by API key" value={key ?? "all"} triggerClassName="[&>span]:truncate"
          contentClassName="max-w-[calc(100vw-2rem)] [overflow-wrap:anywhere]"
          options={options(labels, "All keys", key)} onValueChange={id => filter("key", id)}/>
        <PageActions query={keys} label="keys"/>
      </div>
    </div>
    <ListPanel busy={runs.isLoading}>
      {runs.isLoading && <LoadingText className={card}>Loading activity…</LoadingText>}
      {runs.isError && !runs.data && <Message variant="danger">Couldn’t load API activity.</Message>}
      {runs.data?.length === 0 && <EmptyState icon={ActivityIcon}
        title={template || key ? "No API runs match this view" : "No API runs yet"}
        description={template || key ? "Choose another key or template to see more runs." : "Your first API call will appear here with its status and cost."} />}
      {runs.data?.map(run => <article key={run.taskId} className={`flex flex-wrap items-center justify-between gap-3 ${card}`}>
        <div className="min-w-0 space-y-1">
          <button type="button" className={`inline-flex max-w-full items-center gap-2 text-left hover:underline ${rowHeading}`}
            onClick={() => select(run)}>{run.name || run.taskId}<ArrowUpRight size={14} className="shrink-0" /></button>
          <p className={`[overflow-wrap:anywhere] ${hintStyle}`}>
            {run.templateId ? `${names.get(run.templateId) ?? "Template"} v${run.templateVersion}` : "Direct"}
            {run.keyId && " · " + (labels.get(run.keyId) || run.keyId.slice(0, 8))}{run.synthetic && " · Synthetic"}
          </p>
          <p className={hintStyle}>{shortDate(run.createdAt)} · {run.itemCount} {run.itemCount === 1 ? "item" : "items"}</p>
        </div>
        <div className="flex flex-wrap items-center gap-4 text-sm">
          <span className={run.status === "Failed" ? "text-rose-700 dark:text-rose-300" : labelStyle}>
            {run.status === "InProgress" ? "Running" : run.status}
          </span>
          <span className={`tabular-nums ${hintStyle}`}>{run.chargedUsd != null ? money(run.chargedUsd) + " charged" :
            run.status === "Failed" ? "$0 charged" : money(run.maximumUsd) + " reserved"}</span>
        </div>
      </article>)}
      <PageActions query={runs} label="runs"/>
    </ListPanel>
    {selected && <RunDialog run={selected} onDismiss={() => select(undefined)}/>}
  </section>;
}
