const phases = new Set(["signature", "binding", "processor", "capture", "translation", "objective"]);

export interface LibraryChoice { task: string; className: string }

export function readLibraryChoices(raw: unknown): LibraryChoice[] | undefined {
  if (!Array.isArray(raw) || !raw.length || raw.length > 32) return;
  const seen = new Set<string>();
  const choices: LibraryChoice[] = [];
  for (const item of raw) {
    if (!item || typeof item !== "object" || Object.keys(item).length !== 2) return;
    const { task, className } = item;
    if (typeof task !== "string" || !/^[a-z0-9][a-z0-9_-]{0,95}$/.test(task) ||
        typeof className !== "string" || !/^[A-Za-z]\w{0,95}$/.test(className)) return;
    const key = task + "/" + className;
    if (seen.has(key)) return;
    seen.add(key);
    choices.push({ task, className });
  }
  return choices;
}

export interface CaptureDiagnostic {
  stage: string;
  required?: string[];
  optional?: string[];
  invalidParameters?: number[];
}

function names(value: unknown): value is string[] {
  return Array.isArray(value) && value.length <= 32 &&
    value.every(name => typeof name === "string" && /^[A-Za-z]\w{0,95}$/.test(name));
}

/** Diagnostics describe a trusted library signature or positions in the user's own list. */
export function readDiagnostic(raw: unknown): CaptureDiagnostic | undefined {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return;
  const { version, stage, required, optional, invalidParameters } = raw as Record<string, unknown>;
  if (version !== 1 || typeof stage !== "string" || !phases.has(stage)) return;
  const count = Object.keys(raw).length;
  if (count === 2) return { stage };
  if (stage === "signature" && count === 4 && names(required) && names(optional)) {
    const n = required.length + optional.length;
    if (n && n <= 32 && new Set([...required, ...optional]).size === n) return { stage, required, optional };
  }
  if (stage === "objective" && count === 3 && Array.isArray(invalidParameters) && invalidParameters.length &&
    invalidParameters.length <= 32 && invalidParameters.every((index, i) =>
      Number.isInteger(index) && index >= 0 && index < 1023 && (!i || index > invalidParameters[i - 1])))
    return { stage, invalidParameters };
}
