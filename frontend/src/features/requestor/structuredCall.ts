export const record = (item: unknown): item is Record<string, unknown> =>
  item != null && typeof item === "object" && !Array.isArray(item);
export const identifier = (name: unknown): name is string =>
  typeof name === "string" && /^[A-Za-z]\w{0,95}$/.test(name);
const integer = (n: unknown, min: number, max = 2147483647): n is number =>
  typeof n === "number" && Number.isInteger(n) && n >= min && n <= max;
const scalar = (value: unknown) =>
  value === null || typeof value === "boolean" || (typeof value === "string" && value.length <= 4096) ||
  (typeof value === "number" && Number.isFinite(value) && (!Number.isInteger(value) || Number.isSafeInteger(value)));

export interface CallPort { name: string; dtype: string; shape: (string | number)[] }
interface Range { min: number; max: number; example?: number }
interface Call {
  data: Record<string, unknown>;
  inputs: CallPort[];
  outputs: string[];
  dimensions: Map<string, Range>;
  training: boolean;
}

export function validBounds(bound: unknown): bound is Range {
  return record(bound) && Object.keys(bound).every(k => ["min", "max", "example"].includes(k)) &&
    integer(bound.min, 1) && integer(bound.max, bound.min + 1) &&
    (bound.example === undefined || integer(bound.example, bound.min, bound.max));
}

function matchingAxes({ data: { relations }, dimensions }: Call): boolean {
  if (relations === undefined) return true;
  if (!record(relations) || !Object.keys(relations).length) return false;
  return Object.entries(relations).every(([name, rule]) => {
    if (!record(rule) || Object.keys(rule).length !== 3 || !identifier(rule.base) || Object.hasOwn(relations, rule.base) ||
        !integer(rule.scale, 1, 65536) || !integer(rule.offset, -2147483647)) return false;
    const source = dimensions.get(rule.base);
    const target = dimensions.get(name);
    return !!source && !!target && source.min * rule.scale + rule.offset === target.min &&
      source.max * rule.scale + rule.offset === target.max &&
      (target.example === undefined || (source.example ?? Math.max(2, source.min)) * rule.scale + rule.offset === target.example);
  });
}

function decoderState({ inputs, outputs, data, dimensions, training }: Call,
  tree: Record<string, unknown>, state: unknown): string[] | undefined {
  if (training || !record(state) || Object.keys(state).length !== 2 ||
      (state.kind !== "static" && state.kind !== "dynamic") || !Array.isArray(state.layers) ||
      !state.layers.length || state.layers.length > 63 ||
      !state.layers.every(pair => Array.isArray(pair) && pair.length === 2 && pair.every(identifier)) ||
      Object.keys(tree).length !== 3 || !record(data.constants) || data.constants.use_cache !== true ||
      Object.keys(data.constants).length !== 1) return;
  const ids = inputs.find(p => p.name === tree.input_ids);
  const mask = inputs.find(p => p.name === tree.attention_mask);
  const keys = state.layers.flat() as string[];
  const first = inputs.find(p => p.name === keys[0]);
  if (ids?.dtype !== "int64" || mask?.dtype !== "int64" || !first || ids.shape.length !== 2 ||
      mask.shape.length !== 2 || ids.shape[1] !== 1 || first.shape.length !== 4 ||
      !["float32", "float16", "bfloat16"].includes(first.dtype)) return;
  const [batch, context] = mask.shape;
  const [rows, heads, length, width] = first.shape;
  if (batch === 0 || !identifier(context) || batch === context || rows !== batch || ids.shape[0] !== batch ||
      !integer(heads, 1) || !integer(width, 1) || keys.some(k => {
        const port = inputs.find(p => k === p.name);
        return port?.dtype !== first.dtype || port.shape.length !== 4 ||
          port.shape.some((axis, i) => axis !== first.shape[i]);
      })) return;
  if (state.kind === "static") {
    if (data.relations !== undefined || !integer(length, dimensions.get(context)!.max)) return;
  } else {
    if (!identifier(length) || length === batch || !record(data.relations) || Object.keys(data.relations).length !== 1) return;
    const rule = data.relations[context];
    if (!record(rule) || rule.base !== length || rule.scale !== 1 || rule.offset !== 1) return;
  }
  const paths = data.outputPaths;
  if (!record(paths) || !outputs.includes("logits") || outputs.length !== keys.length + 1 ||
      (paths.logits ?? "logits") !== "logits") return;
  const required = new Set(keys.map((_, i) => "past_key_values." + Math.floor(i / 2) + "." + i % 2));
  if (outputs.some(p => p !== "logits" && (typeof paths[p] !== "string" || !required.delete(paths[p])))) return;
  return keys;
}

export function structureError(call: Call): string | undefined {
  const { data, inputs, outputs, training } = call;
  const { inputTree, positional = false, constants = {}, outputPaths = {}, seed = 0 } = data;
  const available = new Set(inputs.map(p => p.name));
  if (!integer(seed, 0, Number.MAX_SAFE_INTEGER) || typeof positional !== "boolean")
    return "Check the seed and whether the arguments use positional order.";
  if (!record(constants) || Object.keys(constants).length > 128 ||
      Object.entries(constants).some(([k, v]) => !identifier(k) || available.has(k) || !scalar(v)))
    return "Give each constant a separate name and a simple value.";
  if (!record(outputPaths) || Object.entries(outputPaths).some(([k, v]) => !outputs.includes(k) ||
      typeof v !== "string" || v.length > 512 || v.split(".").some(part => !identifier(part) && !/^\d+$/.test(part))))
    return "Use output names with a path such as scores.0.";
  if (!matchingAxes(call)) return "Check each related dimension against its base, scale, offset and size limits.";
  if (inputTree === undefined) return;
  let left = 256;
  let cacheError = false;
  function visit(node: unknown, depth: number, cache = false): boolean {
    if (--left < 0 || depth > 8) return false;
    if (typeof node === "string") return available.delete(node);
    if (!record(node) || Object.keys(node).length !== 1) return false;
    if (cache && Object.hasOwn(node, "cache") && record(inputTree)) {
      const keys = decoderState(call, inputTree, node.cache);
      if (!keys) cacheError = true;
      return !!keys?.every(k => visit(k, depth + 1));
    }
    if (record(node.dict))
      return Object.keys(node.dict).length > 0 && Object.entries(node.dict).every(([key, child]) =>
        identifier(key) && visit(child, depth + 1));
    const items = node.list ?? node.tuple;
    return Array.isArray(items) && !!items.length && items.every(child => visit(child, depth + 1));
  }
  const ok = positional
    ? Array.isArray(inputTree) && inputTree.length > 0 && inputTree.every(node => visit(node, 1))
    : record(inputTree) && Object.entries(inputTree).every(([key, node]) =>
      identifier(key) && !Object.hasOwn(constants, key) && visit(node, 1, key === "past_key_values"));
  if (cacheError) return training ? "Decoder states are available during inference." :
    "Check the context size, attention mask and key and value tensors for each decoder layer.";
  if (!ok || available.size) return "Use each input once in the argument structure. Nest dictionaries, lists or tuples up to eight levels.";
}
