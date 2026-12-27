/** A small reproducible local PRNG for sampling, never for keys or identifiers. */
function uniform(seed: number) {
  return () => {
    seed = (seed + 0x6d2b79f5) >>> 0;
    let bits = Math.imul(seed ^ seed >>> 15, seed | 1);
    bits ^= bits + Math.imul(bits ^ bits >>> 7, bits | 61);
    return (((bits ^ bits >>> 14) >>> 0) + 0.5) / 4294967296;
  };
}

/** NumPy 1.0, contiguous little-endian FP32. Keep noise binary all the way to the worker. */
export function generateNoise(shape: number[], seed: number, limit: number) {
  const count = shape.reduce((n, d) => n * d, 1);
  if ((shape.length !== 4 && shape.length !== 5) || shape[0] !== 1 ||
      !shape.every(d => Number.isSafeInteger(d) && d > 0) || count > 8_388_608 ||
      !Number.isInteger(seed) || seed < 0 || seed > 0xffff_ffff) throw new Error("Invalid noise dimensions or seed.");
  const params = "{'descr': '<f4', 'fortran_order': False, 'shape': (" + shape.join(", ") + "), }";
  const offset = Math.ceil((10 + params.length + 1) / 64) * 64;
  if (offset + count * 4 > limit) throw new Error("Choose fewer frames or a smaller image for this model.");
  const buffer = new ArrayBuffer(offset + count * 4);
  const bytes = new Uint8Array(buffer);
  bytes.set([0x93, 78, 85, 77, 80, 89, 1, 0]);
  const data = new DataView(buffer);
  data.setUint16(8, offset - 10, true);
  bytes.set(new TextEncoder().encode(params.padEnd(offset - 11, " ") + "\n"), 10);
  const sample = uniform(seed);
  for (let index = 0; index < count; index += 2) {
    const radius = Math.sqrt(-2 * Math.log(sample()));
    const angle = 2 * Math.PI * sample();
    data.setFloat32(offset + index * 4, radius * Math.cos(angle), true);
    if (index + 1 < count) data.setFloat32(offset + (index + 1) * 4, radius * Math.sin(angle), true);
  }
  return new File([buffer], "latents.npy", { type: "application/octet-stream" });
}
