// A plain one-dimensional float32 array with a correctly aligned NumPy header.
export function trainingArray(rows, version = 1) {
  const buffer = Buffer.alloc(128 + rows * 4);
  const start = version === 1 ? 10 : 12;
  buffer.set([0x93, 78, 85, 77, 80, 89, version, 0]);
  buffer.writeUIntLE(128 - start, 8, start - 8);
  buffer.write(`{'descr': '<f4', 'fortran_order': False, 'shape': (${rows},), }`.padEnd(127 - start) + "\n", start);
  return buffer;
}
