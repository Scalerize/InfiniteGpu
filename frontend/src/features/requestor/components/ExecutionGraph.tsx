import { useId, useLayoutEffect, useRef, useState } from "react";
import { Monitor, TimerReset, TriangleAlert } from "lucide-react";
import { type Box, type GraphLayout, decoderPart, parallelGroups, routeEdges } from "../subtaskGraph";
import type { SubtaskDto } from "../types";
import { workLabel } from "../workResults";
import { hintStyle } from "./request/formStyles";
import "./execution-graph.css";

export function ExecutionEdges({ plan }: { plan: GraphLayout }) {
  const marker = useId();
  const svg = useRef<SVGSVGElement>(null);
  const [{ lines, groups }, setRoutes] = useState<{
    lines: ReturnType<typeof routeEdges>; groups: ReturnType<typeof parallelGroups>;
  }>({ lines: [], groups: [] });
  useLayoutEffect(() => {
    const root = svg.current?.parentElement;
    if (!root) return;
    const elements = [...root.querySelectorAll<HTMLButtonElement>("[data-execution-node]")];
    const update = () => {
      const area = root.getBoundingClientRect();
      const bounds = elements[0]?.closest("td")?.getBoundingClientRect();
      if (!bounds) return setRoutes({ lines: [], groups: [] });
      const boxes = new Map<string, Box>();
      for (const element of elements) {
        const rect = element.getBoundingClientRect();
        boxes.set(element.dataset.executionNode!, { x: rect.x - area.x, y: rect.y - area.y,
          right: rect.right - area.x, bottom: rect.bottom - area.y, center: rect.x + rect.width / 2 - area.x });
      }
      setRoutes({
        lines: routeEdges(plan, boxes, [bounds.left + 8 - area.x, bounds.right - area.x - 8]),
        groups: parallelGroups(plan, boxes),
      });
    };
    const observer = new ResizeObserver(update);
    observer.observe(root);
    for (const node of elements) {
      observer.observe(node);
      const row = node.closest("tr");
      if (row) observer.observe(row);
    }
    const scroll = root.querySelector("table")?.parentElement;
    scroll?.addEventListener("scroll", update, { passive: true });
    update();
    return () => { observer.disconnect(); scroll?.removeEventListener("scroll", update); };
  }, [plan]);
  return <svg ref={svg} aria-hidden="true" className="pointer-events-none absolute inset-0 size-full text-indigo-400 dark:text-indigo-500">
    <defs>
      <marker id={marker} viewBox="0 0 8 8" refX="7" refY="4" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
        <path d="M0 0 8 4 0 8 2 4Z" fill="currentColor" />
      </marker>
    </defs>
    {groups.map(group => <path key={group.id} data-parallel={group.id} d={group.path}
      stroke="currentColor" strokeWidth="1.6" fill="none" />)}
    {lines.map(line => <path key={line.id} data-dependency={line.id} d={line.path} stroke="currentColor"
      strokeWidth="1.6" strokeDasharray={line.retry ? "4 3" : undefined} fill="none" markerEnd={`url(#${marker})`} />)}
  </svg>;
}

/** The highlighted column identifies a part, independently of its progress and size. */
function PartPosition({ part, count }: { part: number; count: number }) {
  if (count > 12) return null;
  return <svg aria-hidden="true" className="shrink-0" width={count * 4 + 1} height="12" viewBox={`0 0 ${count * 4 + 1} 12`}>
    {Array.from({ length: count }, (_, i) =>
      <rect key={i} x={i * 4 + 1} y="1" width="3" height="10" rx="0.6" fill="currentColor"
        opacity={i === part - 1 ? 1 : .22} />)}
  </svg>;
}

export function ExecutionNodeCell({ row, plan, graph, open }: {
  row: SubtaskDto; plan: GraphLayout; graph: boolean; open: () => void;
}) {
  const node = plan.byId.get(row.id);
  const work = workLabel(row);
  if (!node) return <div className="text-sm font-medium text-slate-800 [overflow-wrap:anywhere] dark:text-slate-100">
    {work.title}{work.detail && <p className={hintStyle}>{work.detail}</p>}</div>;
  const parents = plan.parents(row.id);
  const layers = node.firstLayer == null || node.lastLayer == null ? undefined :
    node.firstLayer === node.lastLayer ? `Layer ${node.firstLayer}` : `Layers ${node.firstLayer}–${node.lastLayer}`;
  const group = decoderPart(node.decoder);
  const sections = node.decoder?.streamWeights || node.decoder?.phaseWeights;
  const allocation = group?.label ?? (sections ? "Loads in sections" : undefined);
  const description = layers ?? (node.phase === "pipeline" ? `Item ${node.itemIndex + 1} of ${node.itemCount}` : work.title);
  const detail = layers || node.phase === "pipeline" ? "" : work.detail;
  const outside = parents.filter(p => !p.visible);
  const from = graph ? outside : parents;
  const alias = node.pc ?? (row.status === "Pending" ? "Waiting" : "Unassigned");
  const error = node.incident === "Error";
  const incident = error ? "Failed" : node.incident;
  const replacement = node.replacedBy && plan.byId.get(node.replacedBy);
  return <div className={graph ? "execution-node-wrap" : "space-y-1"}>
    <button type="button" className={graph ? "execution-node" : "text-left hover:underline"}
      data-incident={node.incident} data-execution-node={row.id} data-lane={node.lane} data-replaced={!!node.replacedBy} onClick={open}
      aria-label={`S${node.ordinal} · ${alias} · ${incident ? incident + " · " : ""}${description}${allocation ? ", " + allocation : ""}${parents.length ? " from " + parents.map(p => p.label).join(", ") : ""}. View timeline`}>
      <span className={`flex items-center gap-1.5 text-xs font-semibold ${graph ? "justify-center" : ""} ${error
        ? "text-rose-800 dark:text-rose-200" : "text-slate-800 dark:text-slate-100"}`}>
        {error ? <TriangleAlert className="shrink-0" size={14} /> : node.replacedBy ? <TimerReset size={14} /> : <Monitor className="shrink-0 text-indigo-500 dark:text-indigo-300" size={14} />}
        <span><span className="font-medium text-slate-500 dark:text-slate-400">S{node.ordinal} · </span>{alias}</span>
      </span>
      <span className="block text-[11px] leading-4 text-slate-600 dark:text-slate-300">{description}</span>
      {allocation && <span className={`flex items-center gap-1.5 text-xs font-medium text-indigo-700 tabular-nums dark:text-indigo-300 ${graph ? "justify-center" : ""}`}>
        {group && <PartPosition part={group.part} count={group.count} />}
        {allocation}
      </span>}
      {detail && <span className="block text-[11px] leading-4">{detail}</span>}
      {incident && <span className={`block text-[11px] font-semibold ${error ? "text-rose-800 dark:text-rose-200" : "text-slate-600 dark:text-slate-300"}`}>
        {incident}{replacement && ` · Retried as S${replacement.ordinal}`}
      </span>}
      {!incident && node.attempt > 1 && <span className="block text-[11px]">Attempt {node.attempt}</span>}
    </button>
    {!!from.length && <span className="block pt-1 text-center text-[11px] text-slate-500 dark:text-slate-300">
      From {from.slice(0, 4).map(p => p.label).join(", ")}{from.length > 4 && ` +${from.length - 4}`}
      {!!outside.length && " · outside this page"}
    </span>}
  </div>;
}
