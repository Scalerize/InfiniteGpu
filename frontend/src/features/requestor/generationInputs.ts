import { generationOptions, type GenerationDraft } from "./generation.ts";
import { tokenPayload } from "./tokenInputs.ts";
import { generateNoise } from "./generateNoise.ts";
import type { OnnxDraft, TensorSource } from "./requestDraft.ts";

type Fields = Pick<OnnxDraft, "inputs" | "outputs" | "targets">;
type Tokens = Record<string, number[]>;

function mismatch(): never {
  throw new Error("The converted model has different inputs or outputs. Check its task and generation settings.");
}

function dimensions(actual: number[] | undefined, ...expected: number[]) {
  return actual?.length === expected.length && actual.every((d, i) => d === expected[i]);
}

export function generationInputs(settings: GenerationDraft, fields: Fields, tokens: Tokens | undefined,
  image: File | null, template: boolean, limit: number): Fields {
  const { task, width, height, frames, guidance, sequenceLength } = generationOptions(settings);
  const output = fields.outputs[0];
  const video = frames !== undefined;
  if (fields.outputs.length !== 1 || output.tensorName !== (video ? "frames" : "images") ||
      !dimensions(output.shape, 1, ...(video ? [frames] : []), 3, height, width)) mismatch();
  const length = tokens?.input_ids?.length;
  if (!tokens || !length || length > 512 || (sequenceLength !== undefined && length !== sequenceLength) ||
      (guidance > 1) !== Object.hasOwn(tokens, "negative_input_ids")) mismatch();
  const expected = new Set(["latents", ...Object.keys(tokens)]);
  if (task === "image-to-video") expected.add("image");
  const inputs = fields.inputs.map((row): TensorSource => {
    if (!expected.delete(row.tensorName)) mismatch();
    switch (row.tensorName) {
      case "latents": {
        if (row.shape?.length !== (video ? 5 : 4)) mismatch();
        const file = template ? null : generateNoise(row.shape, Number(settings.seed), limit);
        return { ...row, payloadType: "Binary", file };
      }
      case "image":
        if (task !== "image-to-video" || !dimensions(row.shape, 1, 3, height, width) || !template && !image) mismatch();
        return { ...row, payloadType: "Binary", file: template ? null : image };
      case "input_ids":
      case "negative_input_ids":
      case "attention_mask":
      case "negative_attention_mask": {
        const payload = tokenPayload(tokens, row, length);
        return { ...row, payloadType: "Json", payload: template ? "" : payload };
      }
      default: return mismatch();
    }
  });
  if (expected.size) mismatch();
  return { ...fields, inputs, outputs: [{ ...output, payloadType: "Binary", video, fileFormat: video ? "mp4" : "png" }] };
}

/** Center crop locally so the single RGB frame exactly matches the exported signature. */
export async function generationImage(settings: GenerationDraft, limit: number, signal: AbortSignal) {
  if (settings.task !== "image-to-video" || !settings.image) return null;
  signal.throwIfAborted();
  const { width, height } = generationOptions(settings);
  const image = await createImageBitmap(settings.image).catch(() => {
    throw new Error("Couldn’t read this image. Choose a PNG, JPEG or WebP file.");
  });
  try {
    signal.throwIfAborted();
    if (!image.width || !image.height || image.width * image.height > 64 * 1024 * 1024)
      throw new Error("Choose a starting image up to 64 megapixels.");
    const scale = Math.max(width / image.width, height / image.height);
    const w = width / scale, h = height / scale;
    const canvas = document.createElement("canvas");
    canvas.width = width;
    canvas.height = height;
    const context = canvas.getContext("2d", { alpha: false });
    if (!context) throw new Error("Couldn’t resize this image on this PC.");
    context.drawImage(image, (image.width - w) / 2, (image.height - h) / 2, w, h, 0, 0, width, height);
    const png = await new Promise<Blob | null>(resolve => canvas.toBlob(resolve, "image/png"));
    signal.throwIfAborted();
    if (!png || !png.size || png.size > limit) throw new Error("Use a smaller image size.");
    return new File([png], "image.png", { type: "image/png" });
  } finally {
    image.close();
  }
}
