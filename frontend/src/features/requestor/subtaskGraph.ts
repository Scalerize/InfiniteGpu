import type { DecoderNode, ExecutionNode } from "./api/taskEvidence";
import type { SubtaskDto } from "./types";

export type PlacedNode = ExecutionNode & { ordinal: number; lane: "left" | "center" | "right" };

export function decoderPart(decoder?: DecoderNode | null) {
  const part = decoder?.part;
  const count = decoder?.parts;
  if (part != null && count != null && Number.isInteger(part) && Number.isInteger(count) &&
      part > 0 && part <= count && count > 1)
    return { part, count, label: `Part ${part} of ${count}` };
}

export function decoderDetail(decoder?: DecoderNode | null) {
  if (!decoder) return;
  const description: string[] = [];
  const group = decoderPart(decoder);
  if (group) {
    description.push(group.label);
    for (const [value, unit] of [[decoder.heads, "attention head"], [decoder.neurons, "channel"],
      [decoder.tokens, "output row"]] as const) {
      if (value != null && value > 0) description.push(`${value.toLocaleString()} ${unit}${value === 1 ? "" : "s"}`);
    }
  }
  if (decoder.sliceWeightRows) description.push("Reads the model a few rows at a time");
  else if (decoder.phaseWeights) description.push("Loads each section as needed");
  else if (decoder.streamWeights) description.push("Reads weights from local storage");
  return description.join(" · ");
}

/** Sorting follows the execution plan. Equal levels do not imply a dependency. */
export function graphLayout(nodes: ExecutionNode[], rows: SubtaskDto[]) {
  const byId = new Map<string, PlacedNode>();
  const widths = new Map<number, number>();
  for (const node of nodes) widths.set(node.level, 1 + (widths.get(node.level) ?? 0));
  const indices = new Map<number, number>();
  let parts = 0;
  let sectioned = false;
  nodes.forEach((node, i) => {
    const index = indices.get(node.level) ?? 0;
    const group = decoderPart(node.decoder);
    if (!node.replacedBy) {
      parts = Math.max(parts, group?.count ?? 0);
      sectioned ||= !!(node.decoder?.streamWeights || node.decoder?.phaseWeights);
    }
    const branch = !group && (widths.get(node.level) ?? 0) > 1 && node.predecessors.length > 0;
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
  return { ordered, byId, parents, parts, sectioned };
}

export type GraphLayout = ReturnType<typeof graphLayout>;
export interface Box { x: number; y: number; right: number; bottom: number; center: number }
export interface Link { id: string; path: string; retry: boolean }

/** A shared bracket groups simultaneous work. It has no arrowhead and never
 * creates a predecessor between PCs reading the same layers. */
export function parallelGroups(plan: GraphLayout, boxes: Map<string, Box>) {
  const groups = new Map<string, Box[]>();
  if (plan.parts > 1) for (const row of plan.ordered) {
    const node = plan.byId.get(row.id);
    const box = boxes.get(row.id);
    if (!node || !box || node.replacedBy || !decoderPart(node.decoder)) continue;
    const id = `${node.stage ?? "decoder"}/${node.level}/${node.firstLayer}/${node.lastLayer}`;
    const group = groups.get(id) ?? [];
    group.push(box);
    groups.set(id, group);
  }
  return [...groups].flatMap(([id, group]) => {
    if (group.length < 2) return [];
    const x = Math.min(...group.map(box => box.x)) - 12;
    const mid = (box: Box) => (box.y + box.bottom) / 2;
    const first = group[0], last = group[group.length - 1];
    const path = `M${first.x},${mid(first)} H${x + 5} q-5,0 -5,5 V${mid(last) - 5} q0,5 5,5 H${last.x}` +
      group.slice(1, -1).map(box => ` M${x},${mid(box)} H${box.x}`).join("");
    return [{ id, path }];
  });
}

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
