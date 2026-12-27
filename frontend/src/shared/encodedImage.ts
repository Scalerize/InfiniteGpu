import { isKernelProfile, type KernelProfile } from "./kernelProfile.ts";

/** Display metadata only. The worker always checks the submitted graph before decoding bytes. */
export interface ImagePort {
  encodedImage?: true;
  shared?: boolean;
  dataType?: string;
  shape?: number[];
}

export function encodedImage(port?: ImagePort): boolean {
  const shape = port?.shape;
  if (port?.encodedImage !== true || port.shared || port.dataType !== "uint8" ||
      !Array.isArray(shape) || shape.length !== 1) return false;
  const [length] = shape;
  return length === -1 || (Number.isSafeInteger(length) && length > 0 && length <= 2147483647);
}

export function inspectedImage(port?: ImagePort, profile?: KernelProfile) {
  return encodedImage(port) && isKernelProfile(profile) && profile.cpuOnly === true && (profile.types & (1 << 2)) !== 0;
}

export const numericFormats = ["npy", "npz", "json"];
export const imageFormats = ["png", "jpg", "jpeg", "webp", "bmp", "tiff", "tif"];
const encodedFormats = [...imageFormats, "apng", "jp2", "j2k", "jpc", "pbm", "pgm", "pnm", "ppm", "pxm"];
export const imageInputFormats = [...encodedFormats, ...numericFormats];

export function imageLengthError(port: ImagePort, extension: string, bytes: number) {
  if (!encodedImage(port) || !encodedFormats.includes(extension)) return;
  const expected = port.shape?.[0] ?? -1;
  if (expected > 0 && bytes !== expected)
    return `Choose an image file of exactly ${expected.toLocaleString("en-US")} bytes for this input.`;
}

/** Call after the normal JSON tensor shape check. A wrapped tensor may declare its byte type explicitly. */
export function validImageBytes(port: ImagePort, value: unknown) {
  const wrapper = value as { dtype?: string; shape?: unknown[]; data?: unknown } | null;
  const bytes = Array.isArray(value) ? value : wrapper?.data;
  const expected = port.shape?.[0] ?? -1;
  return (!wrapper?.dtype || wrapper.dtype.toLowerCase() === "uint8") &&
    (!wrapper?.shape || wrapper.shape.length === 1) && Array.isArray(bytes) &&
    (expected < 0 || bytes.length === expected) && bytes.every(n => Number.isInteger(n) && n >= 0 && n <= 255);
}
