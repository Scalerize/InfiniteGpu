import { useMutation } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import { parseJwt } from "../../shared/utils/jwt";
import { displayMessage } from "../../shared/utils/displayMessage";
import { useAuthStore, type UserRole } from "./stores/authStore";

const claims = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/";
const roleClaim = "http://schemas.microsoft.com/ws/2008/06/identity/claims/role";

const firstString = (...claims: unknown[]) =>
  claims.find((value): value is string => typeof value === "string" && value.length > 0);

function account(token: string) {
  const payload = parseJwt(token);
  const id = firstString(payload?.sub, payload?.nameid, payload?.[claims + "nameidentifier"]);
  if (!payload || !id) throw new Error("Couldn’t open your account. Please sign in again.");
  const name = Array.isArray(payload.role) ? payload.role[0] : payload[roleClaim] ?? payload.role;
  const role: UserRole = name === "Provider" || name === "Admin" ? name : "Requestor";
  return {
    id,
    userName: firstString(payload.unique_name),
    email: firstString(payload.email, payload[claims + "emailaddress"]),
    role,
  };
}

export function useAccountSession<T>(authenticate: (request: T) => Promise<string>, setError: (message: string) => void,
  onAuthenticated?: (id: string, request: T) => void) {
  const navigate = useNavigate();
  const setAuth = useAuthStore(state => state.setAuth);
  return useMutation({
    mutationFn: authenticate,
    gcTime: 0,
    retry: false,
    onSuccess(token, request) {
      const user = account(token);
      setAuth(user, token);
      onAuthenticated?.(user.id, request);
      void navigate("/", { replace: true });
    },
    onError(reason) {
      setError(reason instanceof TypeError ? "Couldn’t reach InfiniteGPU. Check your connection." :
        displayMessage(reason, "Couldn’t open your account. Please try again."));
    },
  });
}
