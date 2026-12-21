import { useProviderSubtasks } from "./useProviderSubtasks";

export const invalidateDeviceSubtasksKey = ["provider", "subtasks", "device"] as const;

export const useDeviceSubtasksQuery = (identifier?: string | null) =>
  useProviderSubtasks(invalidateDeviceSubtasksKey, identifier ?? null, !!identifier);
