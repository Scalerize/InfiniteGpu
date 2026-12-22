import type { ExecutionNode } from "./api/taskEvidence";
import type { SubtaskDto } from "./types";

export type PlacedNode = ExecutionNode & { ordinal: number; lane: "left" | "center" | "right" };

/** Sorting follows the execution plan. Equal levels do not imply a dependency. */
export function graphLayout(nodes: ExecutionNode[], rows: SubtaskDto[]) {
  const byId = new Map<string, PlacedNode>();
  const widths = new Map<number, number>();
  for (const node of nodes) widths.set(node.level, 1 + (widths.get(node.level) ?? 0));
  const indices = new Map<number, number>();
  nodes.forEach((node, i) => {
    const index = indices.get(node.level) ?? 0;
    const branch = (widths.get(node.level) ?? 0) > 1 && node.predecessors.length > 0;
    const lane = branch ? index % 2 ? "right" : "left" : "center";
    byId.set(node.subtaskId, { ...node, ordinal: i + 1, lane });
    indices.set(node.level, index + 1);
  });
  const ordered = [...rows].sort((a, b) => {
    const x = byId.get(a.id)?.ordinal ?? a.executionSpec?.language?.index ?? Number.MAX_SAFE_INTEGER;
    const y = byId.get(b.id)?.ordinal ?? b.executionSpec?.language?.index ?? Number.MAX_SAFE_INTEGER;
    return x - y;
  });
  const visible = new Set(ordered.map(row => row.id));
  const parents = (id: string) => (byId.get(id)?.predecessors ?? [])
    .map(parent => ({ id: parent, label: byId.has(parent) ? `S${byId.get(parent)?.ordinal}` : parent.slice(0, 8),
      visible: visible.has(parent) }));
  return { ordered, byId, parents };
}

export type GraphLayout = ReturnType<typeof graphLayout>;
export interface Box { x: number; y: number; right: number; bottom: number; center: number }
export interface Link { id: string; path: string; retry: boolean }

/** Adjacent stages connect in the space between rows. Long links run in an empty side lane. */
export function routeEdges(plan: GraphLayout, boxes: Map<string, Box>, gutters: [number, number]) {
  const links: Link[] = [];
  const order = new Map(plan.ordered.map((row, i) => [row.id, i]));
  for (const row of plan.ordered) {
    const end = boxes.get(row.id);
    if (!end) continue;
    for (const parent of plan.parents(row.id)) {
      const start = boxes.get(parent.id);
      if (!start || start.bottom >= end.y) continue;
      const adjacent = (order.get(parent.id) ?? -2) + 1 === order.get(row.id);
      const retry = !!plan.byId.get(parent.id)?.replacedBy;
      let path: string;
      if (adjacent) {
        const d = (end.y - start.bottom) / 2;
        path = `M${start.center},${start.bottom} C${start.center},${start.bottom + d} ${end.center},${end.y - d} ${end.center},${end.y - 2}`;
      } else {
        const right = plan.byId.get(row.id)?.lane === "right" ||
          (plan.byId.get(row.id)?.lane === "center" && plan.byId.get(parent.id)?.lane === "right");
        const side = right ? 1 : -1;
        const x = gutters[right ? 1 : 0];
        const from = (start.y + start.bottom) / 2;
        const to = (end.y + end.bottom) / 2;
        path = `M${right ? start.right : start.x},${from} H${x - side * 6} Q${x},${from} ${x},${from + 6} V${to - 6} Q${x},${to} ${x - side * 6},${to} H${(right ? end.right : end.x) + 2 * side}`;
      }
      links.push({ id: parent.id + row.id, path, retry });
    }
  }
  return links;
}
