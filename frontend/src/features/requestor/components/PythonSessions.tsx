import { useEffect } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Message } from "../../../shared/components/Message";
import { DesktopBridge } from "../../../shared/services/DesktopBridge";
import { activeSession, cancelPython, destinations, pythonSessions, pythonSessionsKey,
  savePythonResults, sessionMessage, sessionStates, type PythonSession } from "../pythonSession";
import { hintStyle, secondaryButton, textButton } from "./request/formStyles";

function SessionRow({ row, account }: { row: PythonSession; account: string }) {
  const cache = useQueryClient();
  const action = useMutation({
    mutationFn: (command: "cancel" | "save") => command === "save"
      ? savePythonResults(row.taskId) : cancelPython(row.taskId).then(() => false),
    retry: false, networkMode: "always", gcTime: 0,
    onSettled: async () => { await cache.invalidateQueries({ queryKey: pythonSessionsKey(account) }); },
  });
  return <li className="space-y-2 px-4 py-3">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div className="min-w-0">
        <h4 className="font-semibold [overflow-wrap:anywhere]">{row.name}</h4>
        <p className={hintStyle}>{row.mode === "training" ? "Training" : "Inference"} · {destinations[row.target]}</p>
      </div>
      <span role="status" className="text-sm">{sessionStates[row.state]}</span>
      {activeSession(row) && row.state !== "canceling" &&
        <button type="button" className={secondaryButton} disabled={action.isPending}
          onClick={() => action.mutate("cancel")}>Cancel run</button>}
      {row.canSaveResults && <button type="button" className={secondaryButton} disabled={action.isPending}
        onClick={() => action.mutate("save")}>Save results</button>}
    </div>
    <p className={hintStyle + " [overflow-wrap:anywhere]"}>{row.delegatedOperations.toLocaleString()} operations delegated · {" "}
      {row.target === "personal" ? "No charge" : `$${row.estimatedUsd} estimated of $${row.maxChargeUsd} USD`}</p>
    {row.canSaveResults && <p className={hintStyle}>Save your results before signing out or closing the app.</p>}
    {action.data && <p role="status" className={hintStyle}>Results saved on this PC.</p>}
    {action.error && <Message variant="danger" compact>{sessionMessage(action.error)}</Message>}
  </li>;
}

export function PythonSessions({ account }: { account: string }) {
  const cache = useQueryClient();
  const sessions = useQuery({
    queryKey: pythonSessionsKey(account), queryFn: pythonSessions,
    refetchInterval: query => query.state.data?.some(activeSession) ? 3000 : 60000,
    refetchOnWindowFocus: true, retry: false, networkMode: "always", gcTime: 0,
  });
  useEffect(() => DesktopBridge.on("runtime:pythonProgress", () => {
    void cache.invalidateQueries({ queryKey: pythonSessionsKey(account) }, { cancelRefetch: false });
  }), [account, cache]);

  if (!sessions.data?.length && !sessions.isError) return null;
  return <section aria-label="Python runs" className="space-y-2">
    <h3 className="text-lg font-semibold">Python runs on this PC</h3>
    {sessions.isError && <Message variant="warning" compact>
      Couldn’t refresh Python runs.{" "}
      <button type="button" className={textButton} disabled={sessions.isFetching}
        onClick={() => void sessions.refetch()}>Retry</button>
    </Message>}
    {!!sessions.data?.length && <ul className="divide-y divide-slate-200 rounded-xl border border-slate-200 bg-white dark:divide-slate-700 dark:border-slate-700 dark:bg-slate-900">
      {sessions.data.map(row => <SessionRow key={row.taskId} account={account} row={row} />)}
    </ul>}
  </section>;
}
