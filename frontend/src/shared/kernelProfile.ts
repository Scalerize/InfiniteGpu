/** Wire format shared with KernelProfileDto. Hardware and provider placement are checked separately. */
export interface KernelProfile {
  version: 1;
  operators: number;
  types: number;
  cpuOnly?: boolean;
}

export function isKernelProfile(value: unknown): value is KernelProfile {
  const profile = value as Partial<KernelProfile> | null;
  if (profile?.version !== 1) return false;
  const { operators, types } = profile;
  const dense = 0x13efe;
  return typeof operators === "number" && Number.isInteger(operators) && operators > 0 && operators <= 0x1ff &&
    typeof types === "number" && Number.isInteger(types) && types >= 0 && types <= dense && (types & ~dense) === 0 &&
    (profile.cpuOnly === undefined || profile.cpuOnly === false || (profile.cpuOnly === true && (operators & 0x100) !== 0));
}
