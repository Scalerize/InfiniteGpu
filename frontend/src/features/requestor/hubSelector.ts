/** Select a repository and optional relative folder or checkpoint. URLs and revisions are separate. */
export function validHubSelector(value: string) {
  const [owner, model, ...folder] = value.split("/");
  return !!owner && !!model && [owner, model].every(part => /^[a-z0-9][\w.-]{0,95}$/i.test(part) &&
    !part.includes("..") && !part.includes("--")) && !/\.git$/i.test(model) &&
    folder.every(part => /^[\w.-]+$/.test(part) && part !== "." && part !== "..");
}

/** Keep the selectable file set identical for local architectures and reviewed training. */
export function programFile(path: string) {
  return path.length <= 384 && /\.(?:gguf|(?:safetensors|bin|pt|pth|ckpt|msgpack|h5)(?:\.index\.json)?)$/i.test(path) &&
    (!/-\d+-of-\d+\.[^.]+$/i.test(path) || /-0*1-of-\d+\.gguf$/i.test(path));
}

export function moduleCheckpoint(value?: string) {
  if (!value) return;
  const [path, pin, ...extra] = value.trim().split("@");
  if (extra.length || !validHubSelector(path) || pin !== undefined && !/^[0-9a-f]{40}$/i.test(pin)) return;
  const [owner, model, ...parts] = path.split("/");
  const file = parts.join("/");
  if (!programFile(file)) return;
  return { model: owner + "/" + model, file, revision: pin?.toLowerCase() };
}
