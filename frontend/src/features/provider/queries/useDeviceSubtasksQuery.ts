import { useProviderSubtasks } from "./useProviderSubtasks";
import type { ProviderFilter } from "../types";

export const invalidateDeviceSubtasksKey = ["provider", "subtasks", "device"] as const;

export const useDeviceSubtasksQuery = (filter: ProviderFilter, enabled: boolean) =>
  useProviderSubtasks(invalidateDeviceSubtasksKey, filter, enabled);
