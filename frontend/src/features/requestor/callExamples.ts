/** These templates only describe the call. Each value still has to be supplied by the requester. */
export const argumentExamples = {
  "Nested inputs": {
    inputs: [
      { name: "x", dtype: "float32", shape: ["batch", "steps", 3] },
      { name: "history", dtype: "float32", shape: ["batch", "extent", 3] },
    ],
    dimensions: { batch: { min: 1, max: 8 }, steps: { min: 1, max: 32 }, extent: { min: 3, max: 65 } },
    relations: { extent: { base: "steps", scale: 2, offset: 1 } },
    positional: true, inputTree: [{ tuple: ["x", { dict: { history: "history" } }] }], outputs: ["scores"],
  },
  "Decoder with memory": {
    inputs: [
      { name: "ids", dtype: "int64", shape: ["batch", 1] },
      { name: "mask", dtype: "int64", shape: ["batch", "context"] },
      { name: "key", dtype: "float32", shape: ["batch", 2, "past", 4] },
      { name: "value", dtype: "float32", shape: ["batch", 2, "past", 4] },
    ],
    inputTree: { input_ids: "ids", attention_mask: "mask",
      past_key_values: { cache: { kind: "dynamic", layers: [["key", "value"]] } } },
    constants: { use_cache: true },
    dimensions: { batch: { min: 1, max: 4 }, past: { min: 1, max: 15 }, context: { min: 2, max: 16 } },
    relations: { context: { base: "past", scale: 1, offset: 1 } },
    outputs: ["logits", "presentKey", "presentValue"],
    outputPaths: { presentKey: "past_key_values.0.0", presentValue: "past_key_values.0.1" },
  },
};
