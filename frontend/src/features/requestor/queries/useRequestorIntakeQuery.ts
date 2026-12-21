import { useQuery } from "@tanstack/react-query";
import { getRequestorIntake } from "../api/requestorIntakeApi";

export const useRequestorIntakeQuery = () =>
  useQuery({
    queryKey: ["requestor-intake"],
    queryFn: ({ signal }) => getRequestorIntake(signal),
    refetchInterval: 60_000,
    refetchOnWindowFocus: true,
    staleTime: 45_000,
  });
