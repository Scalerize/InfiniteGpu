import { host } from "../shared/host";
import { StatusLabel } from "../shared/components/StatusLabel";
import { LoadingText } from "../shared/components/LoadingText";
import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { RowActions } from "../shared/components/RowActions";
import { PanelTopOpen, Copy, MessagesSquare, Pause, Pencil, Play, Plus, Settings2 } from "lucide-react";
import { WorkspacePage } from "../shared/components/WorkspacePage";
import { EmptyState } from "../shared/components/EmptyState";
import { ListPanel } from "../shared/components/ListPanel";
import { Message } from "../shared/components/Message";
import { apiRequest } from "../shared/utils/apiClient";
import { useAuthStore } from "../features/auth/stores/authStore";
import { saveTemplate } from "../features/access/api";
import { card, rowHeading, shortDate } from "../features/access/presentation";
import { NewTaskRequestDialog } from "../features/requestor/components/NewTaskRequestDialog";
import { hintStyle, primaryButton } from "../features/requestor/components/request/formStyles";
import { root, modality, modelName, path, post, route, type Studio, type Summary } from "../features/studio/api";
import { StudioDialog } from "../features/studio/StudioDialog";
import { NameDialog } from "../features/studio/NameDialog";

export default function StudioPage() {
  const account = useAuthStore((s) => s.user?.id) ?? "";
  const { studioId, threadId } = useParams();
  return (
    <>
      <StudioList key={account} account={account} />
      {studioId && <StudioDialog key={account + studioId} account={account} id={studioId} thread={threadId} />}
    </>
  );
}

function StudioList({ account }: { account: string }) {
  const cache = useQueryClient();
  const navigate = useNavigate();
  const key = ["studios", account];
  const [wizard, open] = useState<Studio | "create">();
  const [rename, setRename] = useState<Summary>();
  const list = useQuery({
    queryKey: key,
    queryFn: ({ signal }) => apiRequest<Summary[]>(root, { signal }),
    staleTime: 0,
  });
  const action = useMutation({
    mutationFn: async ({ item, op, name }: { item: Summary; op: string; name?: string }) => {
      if (op === "edit" || op === "duplicate") {
        const studio = await apiRequest<Studio>(path(item.id));
        if (op === "edit") return open(studio);
        const copy = await saveTemplate(
          item.name.slice(0, 120) + " (copy)",
          studio.definition,
          undefined,
          undefined,
          undefined,
          true,
        );
        navigate(route(copy.id));
      } else await post(path(item.id) + "/state", { action: op, revision: item.revision, name });
    },
    onSettled: () => cache.invalidateQueries({ queryKey: key }),
  });
  const create = host.canCreate && (
    <button className={primaryButton + " inline-flex items-center gap-2"} onClick={() => open("create")}>
      <Plus size={16} /> New studio
    </button>
  );
  const error = action.error || (list.data ? null : list.error);
  return (
    <WorkspacePage title="Studio" description="Chat with a model or generate media. Each message starts a task with your saved settings." actions={create}>
      {error && <Message variant="danger">{error.message}</Message>}
      <ListPanel busy={list.isLoading}>
        {list.isLoading && <LoadingText className={card}>Loading studios…</LoadingText>}
        {list.data?.length === 0 && (
          <EmptyState
            icon={MessagesSquare}
            title={host.canCreate ? "Give your model a workspace" : "No studios yet"}
            description={host.canCreate ? "Choose a model and set your preferences to start your first conversation." : "Create a studio on your computer to start a conversation here."}
          />
        )}
        {list.data?.map((item) => {
          const Icon = modality(item.pipeline);
          const ready = item.state === "Published";
          const run = (op: string) => action.mutate({ item, op });
          return (
            <article key={item.id} className={card + " @container"}>
              <div className="flex flex-col gap-4 @[35rem]:flex-row @[35rem]:items-center">
                <Link
                  className="group flex min-w-0 flex-1 items-start gap-3 rounded-lg focus-visible:outline-indigo-500"
                  to={route(item.id)}
                >
                  <span className="mt-0.5 grid size-10 shrink-0 place-items-center rounded-xl bg-indigo-50 text-indigo-600 dark:bg-indigo-500/15 dark:text-indigo-300">
                    <Icon size={21} strokeWidth={1.8} />
                  </span>
                  <div className="min-w-0 space-y-1">
                    <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
                      <h2 className={rowHeading + " group-hover:text-indigo-600 dark:group-hover:text-indigo-300"}>
                        {item.name}
                      </h2>
                      <StatusLabel tone={ready ? "online" : "muted"}>{ready ? "Ready" : "Paused"}</StatusLabel>
                    </div>
                    <p className="truncate text-sm" title={modelName(item)}>
                      {modelName(item)}
                    </p>
                    <p className={hintStyle + " first-letter:uppercase"}>
                      {item.pipeline?.replaceAll("-", " ") ?? "Inference"} · {item.count}{" "}
                      {item.count === 1 ? "conversation" : "conversations"} · {shortDate(item.updatedAtUtc)}
                    </p>
                  </div>
                </Link>
                <RowActions
                  name={item.name}
                  disabled={action.isPending}
                  visible={[
                    { label: "Open", icon: PanelTopOpen, to: route(item.id) },
                    { label: "Edit", icon: Settings2, run: () => run("edit") },
                  ]}
                  more={[
                    { label: "Rename", icon: Pencil, run: () => setRename(item) },
                    ...(host.canCreate ? [{ label: "Duplicate", icon: Copy, run: () => run("duplicate") }] : []),
                    ready
                      ? { label: "Pause", icon: Pause, run: () => run("pause") }
                      : { label: "Resume", icon: Play, run: () => run("resume") },
                  ]}
                  onArchive={() => {
                    if (confirm("Archive this studio and its conversations?")) run("archive");
                  }}
                />
              </div>
            </article>
          );
        })}
      </ListPanel>
      {wizard && (wizard !== "create" || host.canCreate) && (
        <NewTaskRequestDialog
          open
          template
          studio
          editing={wizard === "create" ? undefined : wizard}
          onDismiss={() => open(undefined)}
        />
      )}
      {rename && (
        <NameDialog
          value={rename.name}
          close={() => setRename(undefined)}
          save={(name) => action.mutate({ item: rename, op: "rename", name })}
        />
      )}
    </WorkspacePage>
  );
}
