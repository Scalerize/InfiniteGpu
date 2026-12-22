import type { ModelSignature } from "./contracts.ts";

export function acceptsImageOrPrompt(model: ModelSignature) {
  return model.source === "pipeline" && model.pipeline === "image-text-to-text" &&
    model.inputs.some(field => field.name === "image" && field.optional) &&
    model.inputs.some(field => field.name === "prompt" && field.optional);
}

export function pipelineJsonExample(name: string) {
  if (name === "labels") return ["science", "sports"];
  if (name === "word_boxes") return [["Total", [25, 30, 150, 70]], ["$12", [160, 30, 210, 70]]];
  return [[1, 2]];
}

export function exampleInputs(model: ModelSignature) {
  const fields = model.inputs.filter(field => field.fixed == null && !field.optional);
  if (!fields.length && acceptsImageOrPrompt(model) && !model.inputs.some(field => field.fixed != null))
    return { prompt: "What is the capital of France?" };
  return Object.fromEntries(fields.map(field => {
    if (model.pipeline === "document-question-answering" && field.name === "question")
      return [field.name, "What is the total?"];
    if (field.kind === "text") return [field.name, "Hello"];
    if (field.kind !== "json") return [field.name, { uploadId: "UPLOAD_ID" }];
    return [field.name, model.source === "pipeline" ? pipelineJsonExample(field.name) : [[1, 2]]];
  }));
}
