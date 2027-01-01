import { LoadingText } from "../../shared/components/LoadingText";
import { Message } from "../../shared/components/Message";
import * as Dialog from "@radix-ui/react-dialog";
import { useState, useRef, useEffect } from "react";
import { useNavigate, Link } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Archive, PanelLeft, Pencil, Plus, Search, Settings2, X, Loader2, MessageSquare } from "lucide-react";
import { apiRequest } from "../../shared/utils/apiClient";
import { NewTaskRequestDialog } from "../requestor/components/NewTaskRequestDialog";
import { SubtasksDialog } from "../requestor/components/SubtasksDialog";
import { hintStyle, inputStyle, primaryButton } from "../requestor/components/request/formStyles";
import { iconAction, utc } from "../access/presentation";
import {
  fresh,
  keepsSource,
  restoreInput,
  path,
  post,
  route,
  type Draft,
  type History,
  type Studio,
  type Thread,
} from "./api";
import { NameDialog } from "./NameDialog";
import { Composer } from "./Composer";
import { Exchange } from "./Exchange";
import { StudioModelMenu } from "./StudioModelMenu";
import { useStudioTask } from "./useStudioTask";

function group(date: string) {
  const today = new Date();
  today.setHours(0, 0, 0, 0);
  const day = utc(date);
  if (day >= today) return "Today";
  today.setDate(today.getDate() - 1);
  if (day >= today) return "Yesterday";
  today.setDate(today.getDate() - 6);
  return day >= today ? "Previous 7 days" : "Older";
}

export function StudioDialog({ account, id, thread }: { account: string; id: string; thread?: string }) {
  const cache = useQueryClient();
  const navigate = useNavigate();
  const [sidebar, setSidebar] = useState(() => window.innerWidth >= 768);
  useEffect(() => {
    const wide = window.matchMedia("(min-width: 48rem)");
    const sync = () => setSidebar(wide.matches);
    wide.addEventListener("change", sync);
    return () => wide.removeEventListener("change", sync);
  }, []);
  const [editing, edit] = useState<"settings" | { model?: string; pipeline?: string }>();
  const [taskId, setTaskId] = useState<string>();
  const task = useStudioTask(account, taskId ?? "", !!taskId);
  const [rename, setRename] = useState<Thread>();
  const [query, search] = useState("");
  const [drafts, setDrafts] = useState<Record<string, Draft>>(() => ({ new: fresh() }));
  const [empty] = useState(fresh);
  const draftKey = thread ?? "new";
  const change = (next: Draft) => setDrafts((all) => ({ ...all, [draftKey]: next }));
  const key = ["studios", account, id];
  const info = useQuery({
    queryKey: key,
    queryFn: ({ signal }) => apiRequest<Studio>(path(id), { signal }),
    refetchInterval: (q) => (q.state.data?.conversations.some((c) => c.busy) ? 4000 : false),
    staleTime: 0,
  });
  const data = info.data;
  const history = useQuery({
    queryKey: [...key, thread],
    enabled: !!thread,
    queryFn: ({ signal }) => apiRequest<History>(path(id, thread), { signal }),
    staleTime: 0,
  });
  const current = data?.conversations.find((c) => c.id === thread);
  const threads = data?.conversations.filter((c) => c.title.toLowerCase().includes(query.toLowerCase())) ?? [];
  const update = useMutation({
    mutationFn: ({ item, title }: { item: Thread; title?: string }) =>
      post(path(id, item.id), { title, archive: !title }, "PATCH"),
    onSuccess: (_, v) => {
      if (!v.title && v.item.id === thread) navigate(route(id));
      void cache.invalidateQueries({ queryKey: key });
    },
  });
  const model = thread ? history.data?.definition : data?.definition;
  const turns = thread ? history.data?.turns : [];
  const last = turns?.at(-1);
  const draft = drafts[draftKey] ?? (last && keepsSource(model?.pipeline) ? restoreInput(last, empty, true) : empty);
  const loaded = !!model;
  const scroll = useRef<HTMLDivElement>(null);
  const follow = useRef(true);
  useEffect(() => {
    const el = scroll.current;
    if (!el || !el.firstElementChild) return;
    follow.current = true;
    const observer = new ResizeObserver(() => {
      if (follow.current) el.scrollTop = el.scrollHeight;
    });
    observer.observe(el);
    observer.observe(el.firstElementChild);
    return () => observer.disconnect();
  }, [thread, loaded, editing]);
  const error = update.error || (data ? null : info.error) || (history.data ? null : history.error);
  const closeNav = () => {
    if (window.innerWidth < 768) setSidebar(false);
  };
  const active = data?.template.state === "Published" && (!thread || history.data?.version === data.version);
  return (
    <>
      <Dialog.Root
        open={!editing}
        onOpenChange={(open) => {
          if (!open) navigate("/studio");
        }}
      >
        <Dialog.Portal>
          <Dialog.Overlay className="fixed inset-0 z-50 bg-slate-950/60 backdrop-blur dark:bg-slate-950/80" />
          <Dialog.Content
            aria-describedby={undefined}
            onInteractOutside={(event) => event.preventDefault()}
            className="ig-studio fixed inset-x-4 bottom-4 top-[var(--dialog-top)] z-50 flex flex-col overflow-hidden rounded-2xl outline-none border border-slate-200 bg-white text-slate-900 shadow-xl dark:border-slate-700 dark:bg-slate-950 dark:text-slate-100"
          >
            <header className="flex shrink-0 items-center gap-2 border-b border-slate-200 py-4 pr-4 pl-3 [@media(max-height:480px)]:py-2 dark:border-slate-800">
              <button
                aria-label="Toggle conversations"
                aria-expanded={sidebar}
                className={iconAction}
                onClick={() => setSidebar(!sidebar)}
              >
                <PanelLeft size={19} />
              </button>
              <div className="min-w-0 flex-1">
                <Dialog.Title className={data && model ? "sr-only" : "truncate text-base font-semibold tracking-tight"}>
                  {data?.template.name ?? "Studio"}
                </Dialog.Title>
                {data && model && (
                  <StudioModelMenu studio={data.template.name} displayed={model} configured={data.definition} onChange={edit} />
                )}
              </div>
              {data && (
                <button aria-label="Settings" className={iconAction + " justify-center"} onClick={() => edit("settings")}>
                  <Settings2 size={17} />
                  <span className="max-sm:hidden">Settings</span>
                </button>
              )}
              <Dialog.Close
                aria-label="Back to studios"
                className="shrink-0 rounded-full border border-slate-200 bg-white p-2 text-slate-500 transition hover:bg-slate-50 hover:text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-400 dark:hover:bg-slate-800 dark:hover:text-slate-200"
              >
                <X size={16} />
              </Dialog.Close>
            </header>
            <div className="relative flex min-h-0 flex-1">
              {sidebar && (
                <>
                  <button
                    onClick={closeNav}
                    aria-label="Hide history"
                    className="absolute inset-0 z-10 bg-black/30 md:hidden"
                  />
                  <aside className="z-20 flex h-full w-[min(85vw,17rem)] shrink-0 flex-col gap-3 overflow-y-auto border-r border-slate-200 bg-slate-50 p-4 max-md:absolute dark:border-slate-800 dark:bg-slate-900">
                    <Link
                      to={route(id)}
                      onClick={() => {
                        search("");
                        closeNav();
                      }}
                      className={primaryButton + " flex items-center justify-center gap-2"}
                    >
                      <Plus size={16} />
                      New conversation
                    </Link>
                    <div className="relative">
                      <Search
                        aria-hidden
                        size={16}
                        className="pointer-events-none absolute top-1/2 left-3 -translate-y-1/2 text-slate-500"
                      />
                      <input
                        type="search"
                        placeholder="Search conversations"
                        aria-label="Search conversations"
                        className={inputStyle + " !pl-9"}
                        value={query}
                        onChange={(e) => search(e.target.value)}
                      />
                    </div>
                    <nav aria-label="Conversations">
                      {threads.map((item, i) => (
                        <div key={item.id}>
                          {(!i || group(item.updatedAtUtc) !== group(threads[i - 1].updatedAtUtc)) && (
                            <h3 className={hintStyle + " px-2 pt-4 pb-1 font-semibold"}>{group(item.updatedAtUtc)}</h3>
                          )}
                          <div
                            className={
                              "group flex items-center rounded-lg px-2 hover:bg-slate-200 dark:hover:bg-slate-800 " +
                              (item.id === thread
                                ? "bg-indigo-100/80 font-medium text-indigo-800 dark:bg-indigo-950 dark:text-indigo-200"
                                : "")
                            }
                          >
                            <Link
                              className="flex min-w-0 flex-1 items-center gap-1 py-2.5 text-sm"
                              onClick={closeNav}
                              to={route(id, item.id)}
                            >
                              {item.busy ? (
                                <Loader2 className="shrink-0 animate-spin" size={14} />
                              ) : (
                                <MessageSquare size={14} className="mr-1 shrink-0 opacity-70" />
                              )}
                              <span className="truncate">{item.title}</span>
                              {item.version !== data?.version && <small>v{item.version}</small>}
                            </Link>
                            <button
                              className="rounded-md p-1.5 text-slate-500 hover:bg-white hover:text-indigo-600 focus-visible:opacity-100 dark:text-slate-400 dark:hover:bg-slate-700 dark:hover:text-white md:opacity-0 md:group-focus-within:opacity-100 md:group-hover:opacity-100"
                              aria-label="Rename conversation"
                              onClick={() => setRename(item)}
                            >
                              <Pencil size={13} />
                            </button>
                            <button
                              className="rounded-md p-1.5 text-slate-500 hover:bg-white hover:text-indigo-600 focus-visible:opacity-100 dark:text-slate-400 dark:hover:bg-slate-700 dark:hover:text-white md:opacity-0 md:group-focus-within:opacity-100 md:group-hover:opacity-100"
                              aria-label="Archive conversation"
                              onClick={() => {
                                if (confirm("Archive this conversation?")) update.mutate({ item });
                              }}
                            >
                              <Archive size={13} />
                            </button>
                          </div>
                        </div>
                      ))}
                      {!threads.length && (
                        <p className={hintStyle + " p-2"}>
                          {query ? "No matches" : "Your conversations will appear here."}
                        </p>
                      )}
                    </nav>
                  </aside>
                </>
              )}
              <section className="flex min-w-0 flex-1 flex-col overflow-y-auto">
                {error && (
                  <Message variant="danger" compact className="m-4">
                    {error.message}
                  </Message>
                )}
                <div
                  ref={scroll}
                  onScroll={(e) => {
                    const el = e.currentTarget;
                    follow.current = el.scrollHeight - el.scrollTop - el.clientHeight < 100;
                  }}
                  className={turns?.length === 0 && active ? "hidden" : "min-h-0 flex-1 overflow-y-auto"}
                >
                  <div className="mx-auto flex min-h-full max-w-[46rem] flex-col gap-7 px-4 py-6 select-text sm:px-6 sm:py-7">
                    {(!data || !turns) && !error && <LoadingText>Loading…</LoadingText>}
                    {thread &&
                      model &&
                      turns?.map((turn, position) => (
                        <Exchange
                          key={turn.taskId}
                          account={account}
                          id={id}
                          thread={thread}
                          turn={turn}
                          position={position}
                          model={model}
                          onViewTask={() => setTaskId(turn.taskId)}
                          reuse={
                            active
                              ? (next) => {
                                  change(next);
                                  follow.current = true;
                                  scroll.current?.scrollTo({ top: scroll.current.scrollHeight });
                                }
                              : undefined
                          }
                        />
                      ))}
                  </div>
                </div>
                {data &&
                  model &&
                  turns &&
                  (active ? (
                    <Composer
                      key={draftKey + data.version}
                      account={account}
                      id={id}
                      thread={thread}
                      model={model}
                      turns={turns}
                      draft={draft}
                      change={change}
                      busy={!!current?.busy}
                      onSent={(conversation, next) => {
                        setDrafts((all) => ({ ...all, [draftKey]: fresh(), [conversation]: next }));
                        follow.current = true;
                        if (!thread && window.location.pathname === route(id))
                          navigate(route(id, conversation), { replace: true });
                      }}
                    />
                  ) : (
                    <p className="p-5 text-center text-sm">
                      {data.template.state === "Paused"
                        ? "This studio is paused."
                        : "This conversation uses an older version. Start a new conversation to continue."}
                    </p>
                  ))}
              </section>
            </div>
          </Dialog.Content>
        </Dialog.Portal>
      </Dialog.Root>
      {taskId && (
        <SubtasksDialog
          key={taskId}
          task={task.data}
          taskLabel={task.data?.name?.trim() || "Task details"}
          onDismiss={() => setTaskId(undefined)}
          stacked
          fallback={task.isError
            ? <Message variant="danger">Unable to load this task. Close the details and try again.</Message>
            : <LoadingText>Loading task…</LoadingText>}
        />
      )}
      {editing && data && (
        <NewTaskRequestDialog open template studio editing={data}
          studioModel={editing === "settings" ? undefined : editing} onDismiss={() => edit(undefined)} />
      )}
      {rename && (
        <NameDialog
          value={rename.title}
          close={() => setRename(undefined)}
          save={(title) => update.mutate({ item: rename, title })}
        />
      )}
    </>
  );
}
