import { host } from "../host";
import { DesktopBridge } from "../services/DesktopBridge";
import { appQueryClient } from "../providers/queryClient";
import { useEffect, useMemo, useState } from "react";
import { Navigate, Outlet, useLocation, useNavigate } from "react-router-dom";
import { Menu, X } from "lucide-react";
import {
  useAuthStore,
  type AuthUser,
} from "../../features/auth/stores/authStore";
import { updateProfile } from "../../features/auth/api";
import { UserProfileUpdateDialog } from "../../features/requestor/components/UserProfileUpdateDialog";
import { AppNavigation } from "../components/AppNavigation";
import { useSignalRRefresh } from "../hooks/useSignalRRefresh";
import { localPreview } from "../utils/apiClient";
import scalerize from "../../assets/logo-blue.png";

const deriveNameParts = (user: AuthUser | null) => {
  if (user?.firstName && user?.lastName) {
    return { firstName: user.firstName, lastName: user.lastName };
  }

  return { firstName: "", lastName: "" };
};

const computeInitials = (
  firstName: string,
  lastName: string,
  fallback: string
) => {
  const letters = [firstName, lastName]
    .map((value) => value.trim().charAt(0).toUpperCase())
    .filter(Boolean);

  if (letters.length === 0) {
    return fallback;
  }

  if (letters.length === 1) {
    const solo = letters[0];
    return `${solo}${fallback.charAt(1) || solo}`;
  }

  return `${letters[0]}${letters[1]}`;
};

const resolveUserPresentation = (user: AuthUser | null) => {
  if (!user) {
    return {
      initials: "IG",
      label: "Guest",
      badge: "Unauthenticated",
    };
  }

  let label = user.userName?.trim() || user.email?.trim() || "Account";

  if (user.firstName && user.lastName) {
    label = `${user.firstName} ${user.lastName}`;
  }

  const badge =
    user.role === "Provider"
      ? "Provider account"
      : user.role === "Admin"
      ? "Administrator"
      : "";

  const initials = (() => {
    if (user.firstName && user.lastName) {
      return (user.firstName[0] + user.lastName[0]).toUpperCase();
    }
  
    return `${label[0].toUpperCase()}`;
  })();

  return { initials, label, badge };
};

export const ProtectedAppShell = () => {
  const [mobileNavOpen, setMobileNavOpen] = useState(false);
  const [profileDialogOpen, setProfileDialogOpen] = useState(false);
  const [customName, setCustomName] = useState<{
    firstName: string;
    lastName: string;
  } | null>(null);
  const navigate = useNavigate();
  const location = useLocation();
  const user = useAuthStore((state) => state.user);
  const setAuth = useAuthStore((state) => state.setAuth);
  const token = useAuthStore((state) => state.token);
  const clearAuth = useAuthStore((state) => state.clearAuth);

  // SignalR: invalidate queries when tasks/subtasks change state on the server
  useSignalRRefresh();

  useEffect(() => {
    if (!host.mobile) return;
    // The native worker owns its lease. This signal only refreshes visible UI queries.
    return DesktopBridge.on("app:resume", () => {
      void appQueryClient.invalidateQueries({ type: "active" }, { cancelRefetch: false });
    });
  }, []);

  const derivedNameParts = useMemo(() => deriveNameParts(user), [user]);

  useEffect(() => {
    setCustomName(null);
  }, [user?.id]);

  const currentFirstName = customName?.firstName ?? derivedNameParts.firstName;
  const currentLastName = customName?.lastName ?? derivedNameParts.lastName;

  const userPresentation = useMemo(() => {
    const base = resolveUserPresentation(user);
    // If we have a custom name (optimistic update), use it for display
    const displayName = customName 
      ? `${customName.firstName} ${customName.lastName}`.trim() 
      : base.label;

    return {
      ...base,
      label: displayName !== "" ? displayName : base.label,
      initials: computeInitials(
        currentFirstName,
        currentLastName,
        base.initials
      ),
    };
  }, [currentFirstName, currentLastName, user, customName]);

  if (!user) {
    return <Navigate to="/auth/login" state={{ from: location }} replace />;
  }

  const handleSignOut = () => {
    clearAuth();
    navigate("/auth/login", { replace: true });
  };

  return (
    <div className="flex h-full flex-col bg-slate-100 md:flex-row dark:bg-slate-950">
      <header className="relative flex items-start justify-between bg-white shadow md:hidden dark:bg-slate-900 dark:shadow-slate-800">
        <div className="flex items-center gap-2 px-4 py-3 ">
          <img src={scalerize} alt="" className="size-10 rounded-xl dark:bg-white" />
          <button
            type="button"
            onClick={() => setMobileNavOpen((prev) => !prev)}
            className="inline-flex rounded-md items-center justify-center p-2 text-slate-600 transition hover:bg-slate-50 hover:text-slate-900 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-500 dark:border-slate-700 dark:text-slate-300 dark:hover:bg-slate-800 dark:hover:text-white"
            aria-label="Toggle navigation menu"
            aria-expanded={mobileNavOpen}
            aria-controls="app-navigation"
          >
            {mobileNavOpen ? (
              <X className="h-5 w-5" />
            ) : (
              <Menu className="h-5 w-5" />
            )}
          </button>
          <span className="text-lg font-semibold text-slate-900 dark:text-white">
            InfiniteGPU{localPreview && " · Local"}
          </span>
        </div>
      </header>

      <AppNavigation
        mobileNavOpen={mobileNavOpen}
        onCloseMobileNav={() => setMobileNavOpen(false)}
        userPresentation={userPresentation}
        onRequestProfileUpdate={() => setProfileDialogOpen(true)}
        onSignOut={handleSignOut}
      />

      <main className={`flex-1 overflow-hidden px-6 pt-[calc(1.5rem+10px)] pb-6 md:px-8 md:pt-[calc(2rem+10px)] md:pb-8 ${
        mobileNavOpen ? "hidden md:block" : ""
      }`}>
        <Outlet />
      </main>

      {profileDialogOpen && <UserProfileUpdateDialog
        key={user.id}
        open
        onDismiss={() => setProfileDialogOpen(false)}
        initialFirstName={currentFirstName}
        initialLastName={currentLastName}
        onSubmit={async ({ firstName, lastName }) => {
          const updatedUser = await updateProfile({ firstName, lastName });
          const current = useAuthStore.getState();
          if (current.user?.id !== user.id || current.token !== token) return;
          setAuth({
            ...user,
            firstName: updatedUser.firstName,
            lastName: updatedUser.lastName
          }, token);
          setCustomName({ firstName, lastName });
        }}
      />}
    </div>
  );
};
