import { host } from '../../../shared/host';
import { appQueryClient } from '../../../shared/providers/queryClient';
import { create } from 'zustand';
import { DesktopBridge } from '../../../shared/services/DesktopBridge';

export type UserRole = 'Requestor' | 'Provider' | 'Admin';

export interface AuthUser {
  id: string;
  email?: string;
  userName?: string;
  firstName?: string;
  lastName?: string;
  role: UserRole;
}

export interface AuthState {
  user: AuthUser | null;
  token: string | null;
  setAuth: (user: AuthUser, token?: string | null) => void;
  clearAuth: () => void;
}

const STORAGE_KEYS = {
  token: 'infinitegpu.auth.token',
  user: 'infinitegpu.auth.user'
} as const;

const FALLBACK_STATE: Pick<AuthState, 'user' | 'token'> = {
  user: null,
  token: null
};

const isBrowserEnvironment = typeof window !== 'undefined';

const readStoredAuth = (): Pick<AuthState, 'user' | 'token'> => {
  if (!isBrowserEnvironment) {
    return { ...FALLBACK_STATE };
  }

  try {
    const token = window.localStorage.getItem(STORAGE_KEYS.token);
    const rawUser = window.localStorage.getItem(STORAGE_KEYS.user);
    const user = rawUser ? (JSON.parse(rawUser) as AuthUser) : null;

    if (!token?.trim() || typeof user?.id !== "string" || !user.id.trim()) return { ...FALLBACK_STATE };
    return {
      user,
      token
    };
  } catch {
    return { ...FALLBACK_STATE };
  }
};

const DESKTOP_SYNC_MAX_ATTEMPTS = 8;
const DESKTOP_SYNC_DELAY_MS = 250;

let tokenRevision = 0;
const pushTokenToDesktop = (token: string | null, attempt = 0, revision = ++tokenRevision): void => {
  if (revision !== tokenRevision) return;
  if (!isBrowserEnvironment) {
    return;
  }

  const retry = () => {
    // A prior sign-in must never replace a newer token or undo sign-out.
    if (revision !== tokenRevision || attempt >= DESKTOP_SYNC_MAX_ATTEMPTS) return;
    window.setTimeout(() => pushTokenToDesktop(token, attempt + 1, revision), DESKTOP_SYNC_DELAY_MS);
  };
  if (!DesktopBridge.isAvailable()) return retry();
  const session = host.mobile ? { token, user: token ? getAuthUser() : null, revision } : { token };
  void DesktopBridge.invoke<boolean>('auth:setToken', session).then(accepted => {
    if (accepted === false) retry();
  }, retry);
};

const persistAuth = (user: AuthUser | null, token: string | null) => {
  if (!isBrowserEnvironment) {
    return;
  }

  pushTokenToDesktop(token);
  if (host.mobile) return;
  try {
    if (token) {
      window.localStorage.setItem(STORAGE_KEYS.token, token);
    } else {
      window.localStorage.removeItem(STORAGE_KEYS.token);
    }

    if (user) {
      window.localStorage.setItem(STORAGE_KEYS.user, JSON.stringify(user));
    } else {
      window.localStorage.removeItem(STORAGE_KEYS.user);
    }
  } catch {
    // Intentionally swallow storage errors (e.g. quota, privacy mode)
  }
};

const clearPersistedAuth = () => {
  pushTokenToDesktop(null);
  if (host.mobile || !isBrowserEnvironment) {
    return;
  }

  try {
    window.localStorage.removeItem(STORAGE_KEYS.token);
    window.localStorage.removeItem(STORAGE_KEYS.user);
  } catch {
    // Ignore storage clearing issues silently
  }
};

// On a phone the identity must be verified and persisted by the native vault before opening the workspace.
export async function signIn(user: AuthUser, token: string) {
  if (!host.mobile) {
    useAuthStore.getState().setAuth(user, token);
    return;
  }
  const revision = ++tokenRevision;
  try {
    const accepted = await DesktopBridge.invoke<boolean>('auth:setToken', { user, token, revision });
    if (revision !== tokenRevision || !accepted) throw new Error('Could not confirm your sign-in.');
    if (getAuthUser()?.id && getAuthUser()?.id !== user.id) appQueryClient.clear();
    useAuthStore.setState({ user, token });
  } catch (reason) {
    if (revision === tokenRevision) useAuthStore.getState().clearAuth();
    throw reason;
  }
}

export async function restoreSession() {
  if (host.mobile) {
    const session = await DesktopBridge.invoke<Pick<AuthState, 'user' | 'token'> | null>('auth:getSession');
    if (session && typeof session.user?.id === 'string' && session.user.id.trim() &&
        typeof session.token === 'string' && session.token.trim() &&
        ['Requestor', 'Provider', 'Admin'].includes(session.user.role)) {
      useAuthStore.setState({ user: session.user, token: session.token });
    }
    return;
  }
  const initial = readStoredAuth();
  useAuthStore.setState(initial);
  pushTokenToDesktop(initial.token);
}

export const useAuthStore = create<AuthState>((set) => ({
  ...FALLBACK_STATE,
  setAuth: (user, token = null) => {
    set({ user, token });
    persistAuth(user, token);
  },
  clearAuth: () =>
    set(() => {
      clearPersistedAuth();
      if (host.mobile) appQueryClient.clear();
      return { ...FALLBACK_STATE };
    })
}));

export const getAuthUser = () => useAuthStore.getState().user;
export const getAuthToken = () => useAuthStore.getState().token;
export const isProviderUser = () => getAuthUser()?.role === 'Provider';
