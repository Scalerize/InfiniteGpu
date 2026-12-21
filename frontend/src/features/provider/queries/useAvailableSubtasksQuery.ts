import { useProviderSubtasks } from "./useProviderSubtasks";

export const invalidateAvailableSubtasksKey = ["provider", "subtasks", "available"] as const;

export const useAvailableSubtasksQuery = (enabled = true) =>
  useProviderSubtasks(invalidateAvailableSubtasksKey, null, enabled);
