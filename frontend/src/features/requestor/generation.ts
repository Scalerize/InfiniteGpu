export const generationTasks = {
  "text-to-video": "Generate a video from text",
  "image-to-video": "Animate an image",
  "text-to-image": "Generate an image from text",
};

export type GenerationTask = keyof typeof generationTasks;

export interface GenerationDraft {
  task: GenerationTask;
  prompt: string;
  negativePrompt: string;
  image: File | null;
  seed: string;
  width: string;
  height: string;
  frames: string;
  steps: string;
  guidance: string;
  sequenceLength: string;
}

export const newGeneration = (task: GenerationTask): GenerationDraft => ({
  task, prompt: "", negativePrompt: "", image: null, seed: "42", width: "256", height: "256",
  frames: "5", steps: "3", guidance: "2", sequenceLength: task === "text-to-image" ? "" : "128",
});

/** Only shape and solver settings plus local tokenizer text cross the desktop bridge. */
export function generationOptions(draft: GenerationDraft) {
  return {
    task: draft.task,
    prompt: draft.prompt,
    negativePrompt: draft.negativePrompt,
    width: Number(draft.width),
    height: Number(draft.height),
    ...(draft.task !== "text-to-image" && { frames: Number(draft.frames) }),
    steps: Number(draft.steps),
    guidance: Number(draft.guidance),
    ...(draft.sequenceLength.trim() && { sequenceLength: Number(draft.sequenceLength) }),
  };
}

function integer(value: number, min: number, max: number) {
  return Number.isInteger(value) && value >= min && value <= max;
}

export function generationError(draft: GenerationDraft, template: boolean, maxBytes: number) {
  const { task, prompt, negativePrompt, width, height, frames, steps, guidance, sequenceLength } = generationOptions(draft);
  if (!Object.hasOwn(generationTasks, task)) return "Choose a supported generation task.";
  if (!prompt.trim() || prompt.length > 4096) return "Enter a prompt of up to 4,096 characters.";
  if (negativePrompt.length > 4096) return "Use up to 4,096 characters for the negative prompt.";
  if (task === "image-to-video" && !template) {
    if (!draft.image?.size || !/\.(?:png|jpe?g|webp)$/i.test(draft.image.name))
      return "Choose a PNG, JPEG or WebP image to animate.";
    if (draft.image.size > maxBytes) return "Choose a smaller starting image.";
  }
  if (![width, height].every(side => integer(side, 16, 2048) && side % 16 === 0))
    return "Set the width and height in multiples of 16, from 16 to 2,048 pixels.";
  if (frames != null && !integer(frames, 1, 129)) return "Choose between 1 and 129 frames.";
  if (width * height * (frames ?? 1) > 16_777_216)
    return "Use fewer frames or a smaller image to stay within the output limit.";
  if (!integer(steps, 1, 16)) return "Choose between 1 and 16 generation steps.";
  if (!(guidance >= 1 && guidance <= 30)) return "Set guidance between 1 and 30.";
  if (guidance === 1 && negativePrompt) return "Increase guidance above 1 to use a negative prompt.";
  if (sequenceLength != null && !integer(sequenceLength, 1, 512)) return "Set the text limit between 1 and 512 tokens.";
  if (!draft.seed.trim() || !integer(Number(draft.seed), 0, 0xffff_ffff)) return "Enter a seed from 0 to 4,294,967,295.";
}
