import type { ModelField } from "../access/contracts";
import { extension } from "../requestor/requestValidation.ts";
import { layout } from "../requestor/npyAssembly.ts";
import { encodedImage, imageInputFormats, imageLengthError } from "../../shared/encodedImage.ts";

export function formats(field: ModelField) {
  const declared = field.format?.split(",").filter(Boolean).map(ext => ext.toLowerCase());
  if (!encodedImage(field)) return declared ?? [];
  return declared ? declared.filter(ext => imageInputFormats.includes(ext)) : imageInputFormats;
}
export const compatible = (field: ModelField, ext: string) =>
  field.fixed == null &&
  ["image", "audio", "binary"].includes(field.kind) &&
  ((!field.format && !encodedImage(field)) || formats(field).includes(ext.toLowerCase()));

export async function validateFile(field: ModelField, file: File) {
  const ext = extension(file);
  if (!compatible(field, ext))
    throw new Error("Choose " + (field.format ?? "a supported file") + " for " + field.name + ".");
  if (!file.size || (field.maxBytes && file.size > field.maxBytes))
    throw new Error("File is empty or too large for " + field.name + ".");
  const sizeError = imageLengthError(field, ext, file.size);
  if (sizeError) throw new Error(sizeError);
  if (ext !== "npy") return;
  const header = new Uint8Array(await file.slice(0, 4106).arrayBuffer());
  if (header.length < 10 || ![147, 78, 85, 77, 80, 89, 1, 0].every((v, i) => header[i] === v))
    throw new Error("Choose a NumPy v1 tensor.");
  const end = 10 + header[8] + 256 * header[9];
  const info = layout(header.slice(10, end));
  if (
    end + info.bytes !== file.size ||
    (field.shape &&
      (field.shape.length !== info.shape.length || field.shape.some((n, i) => n > 0 && info.shape[i] !== n)))
  )
    throw new Error("Tensor size or shape does not match " + field.name + ".");
  const kind = field.dataType?.toLowerCase();
  const types: Record<string, string> = {
    float: "f4",
    double: "f8",
    float16: "f2",
    float32: "f4",
    float64: "f8",
    bool: "b1",
  };
  const expected =
    kind && (types[kind] ?? kind.replace(/^(u?)int(8|16|32|64)$/, (_, u, n) => (u || "i") + Number(n) / 8));
  if (expected && info.dtype.slice(1) !== expected)
    throw new Error("Expected " + field.dataType + " for " + field.name + ".");
}

export async function documentPage(file: File, number: number) {
  const pdf = await import("pdfjs-dist");
  pdf.GlobalWorkerOptions.workerSrc = (await import("pdfjs-dist/build/pdf.worker.min.mjs?url")).default;
  const doc = await pdf.getDocument({ data: await file.arrayBuffer(), isEvalSupported: false }).promise;
  try {
    if (!Number.isInteger(number) || number < 1 || number > doc.numPages)
      throw new Error("Choose a page from 1 to " + doc.numPages + ".");
    const page = await doc.getPage(number);
    const base = page.getViewport({ scale: 1 });
    const viewport = page.getViewport({ scale: Math.min(2, 2048 / Math.max(base.width, base.height)) });
    const canvas = document.createElement("canvas");
    canvas.width = viewport.width;
    canvas.height = viewport.height;
    await page.render({ canvas, viewport }).promise;
    const blob = await new Promise<Blob>((resolve, reject) =>
      canvas.toBlob((b) => (b ? resolve(b) : reject(new Error("Cannot render page."))), "image/png"),
    );
    const boxes: [string, number[]][] = [];
    const unit = (v: number) => Math.max(0, Math.min(1000, Math.round(v * 1000)));
    for (const item of (await page.getTextContent()).items) {
      if (!("str" in item)) continue;
      for (const token of item.str.matchAll(/\S+/g)) {
        const start = item.transform[4] + (item.width * token.index) / item.str.length;
        const [x, y] = viewport.convertToViewportPoint(start, item.transform[5]);
        const [x2, y2] = viewport.convertToViewportPoint(
          start + (item.width * token[0].length) / item.str.length,
          item.transform[5] + item.height,
        );
        boxes.push([
          token[0],
          [
            unit(Math.min(x, x2) / viewport.width),
            unit(Math.min(y, y2) / viewport.height),
            unit(Math.max(x, x2) / viewport.width),
            unit(Math.max(y, y2) / viewport.height),
          ],
        ]);
      }
    }
    return { image: new File([blob], "page-" + number + ".png", { type: "image/png" }), boxes };
  } finally {
    await doc.destroy();
  }
}

export async function recordWav(stream: MediaStream) {
  const context = new AudioContext();
  const recorder = new MediaRecorder(stream);
  const chunks: Blob[] = [];
  recorder.ondataavailable = (e) => chunks.push(e.data);
  const result = new Promise<File>((resolve, reject) => {
    recorder.onerror = () => reject(new Error("Recording failed."));
    recorder.onstop = async () => {
      try {
        const audio = await context.decodeAudioData(await new Blob(chunks).arrayBuffer());
        const samples = audio.getChannelData(0);
        const wav = new DataView(new ArrayBuffer(44 + samples.length * 2));
        const tag = (i: number, v: string) => [...v].forEach((c, j) => wav.setUint8(i + j, c.charCodeAt(0)));
        tag(0, "RIFF");
        wav.setUint32(4, wav.byteLength - 8, true);
        tag(8, "WAVEfmt ");
        wav.setUint32(16, 16, true);
        wav.setUint16(20, 1, true);
        wav.setUint16(22, 1, true);
        wav.setUint32(24, audio.sampleRate, true);
        wav.setUint32(28, audio.sampleRate * 2, true);
        wav.setUint16(32, 2, true);
        wav.setUint16(34, 16, true);
        tag(36, "data");
        wav.setUint32(40, samples.length * 2, true);
        samples.forEach((v, i) => wav.setInt16(44 + i * 2, Math.max(-1, Math.min(1, v)) * 32767, true));
        resolve(new File([wav], "recording.wav", { type: "audio/wav" }));
      } catch (e) {
        reject(e);
      }
    };
  });
  recorder.start();
  return {
    stop: () => {
      if (recorder.state !== "inactive") recorder.stop();
      stream.getTracks().forEach((t) => t.stop());
    },
    result: result.finally(() => context.close()),
  };
}
