const numericTypes = new Set([
  "float", "float32", "float64", "double", "float16", "half", "bfloat16",
  "int8", "uint8", "int16", "uint16", "int32", "uint32", "int64", "uint64",
]);

/** Match the desktop tensor reader. Inspect the input without reserializing any 64-bit integers. */
export function validJsonTensor(source: unknown): boolean {
  let data = source;
  let shape: number[] | undefined;
  let dtype: string | undefined;
  if (source && typeof source === "object" && !Array.isArray(source)) {
    const record = source as Record<string, unknown>;
    data = record.data;
    if ("dtype" in record) {
      if (typeof record.dtype !== "string") return false;
      dtype = record.dtype.toLowerCase();
      if (!numericTypes.has(dtype) && dtype !== "bool" && dtype !== "boolean") return false;
    }
    if ("shape" in record) {
      if (!Array.isArray(record.shape) || record.shape.length > 256 || !record.shape.every(n =>
        Number.isSafeInteger(n) && n >= 0 && n <= 2147483647)) return false;
      shape = record.shape;
    }
  }

  const axes: number[] = [];
  let first = data;
  while (Array.isArray(first)) {
    if (axes.length === 64) return false;
    axes.push(first.length);
    first = first[0];
  }
  if (shape) {
    const count = (values: number[]) => values.reduce((n, dimension) => n * dimension, 1);
    if (count(shape) !== count(axes)) return false;
    if (axes.length > 1 && (axes.length !== shape.length || axes.some((n, i) => n !== shape?.[i]))) return false;
  }
  const bool = dtype ? dtype === "bool" || dtype === "boolean" : typeof first === "boolean";
  const integer = dtype?.includes("int");
  const unsigned = dtype?.startsWith("uint");
  function visit(value: unknown, axis: number): boolean {
    if (axis < axes.length) {
      if (!Array.isArray(value) || value.length !== axes[axis]) return false;
      for (const child of value) if (!visit(child, axis + 1)) return false;
      return true;
    }
    if (bool) return typeof value === "boolean";
    return typeof value === "number" && Number.isFinite(value) &&
      (!integer || Number.isInteger(value)) && (!unsigned || value >= 0);
  }
  return visit(data, 0);
}
