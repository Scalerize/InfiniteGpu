// The desktop checks the actual graph. Older bridges can return a signature without
// a diagnostic, and manual forms may legitimately have no type metadata.
const internalType = /^(?:string|complex(?:64|128)|u?int[24]|float4e2m1|float8(?:e4m3fn(?:uz)?|e5m2(?:fnuz)?|e8m0))$/i;

export class UnsupportedOnnxPortError extends Error {
  constructor() {
    super("Export the model with dense numeric or boolean inputs and outputs. Packed weights can stay inside the graph.");
  }
}

export function checkOnnxPorts(ports: ReadonlyArray<{ dataType?: string | null }>) {
  if (ports.some(port => typeof port.dataType === "string" && internalType.test(port.dataType.trim())))
    throw new UnsupportedOnnxPortError();
}
