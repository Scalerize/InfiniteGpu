import { host } from '../host';
import { mobileApiOrigin } from '../bridgeContract';
import { getAuthToken, useAuthStore } from '../../features/auth/stores/authStore';

type HttpMethod = 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE';

export class ApiRequestError extends Error {
  readonly code?: string;
  readonly status: number;
  readonly alternatives?: unknown;

  constructor(message: string, status: number, code?: string, alternatives?: unknown) {
    super(message);
    this.status = status;
    this.code = code;
    this.alternatives = alternatives;
  }
}

interface ApiRequestOptions<TBody> {
  method?: HttpMethod;
  body?: TBody;
  headers?: Record<string, string>;
  signal?: AbortSignal;
  authenticated?: boolean;
}

const resolveBaseUrl = () => {
  const origin = typeof window === 'undefined' ? undefined : window.DesktopBridge?.apiOrigin;
  if (origin !== undefined) return mobileApiOrigin(origin);
  const configured = import.meta.env.VITE_BACKEND_URL;
  if (configured && configured.length > 0) {
    return configured.replace(/\/+$/, '');
  }

  // Vite dev server proxy can forward /api to backend
  return '';
};

export const API_BASE_URL = resolveBaseUrl();
export const localPreview = API_BASE_URL === "http://localhost:5116";


export async function apiRequest<TResponse, TBody = unknown>(
  path: string,
  options: ApiRequestOptions<TBody> = {}
): Promise<TResponse> {
  const {
    method = 'GET',
    body,
    headers = {},
    signal,
    authenticated = true
  } = options;

  const finalHeaders: Record<string, string> = {
    'Content-Type': 'application/json',
    ...headers
  };

  if (!authenticated) {
    delete finalHeaders['Authorization'];
  }

  const token = authenticated ? getAuthToken() : null;
  if (token) finalHeaders['Authorization'] = `Bearer ${token}`;

  const response = await fetch(`${API_BASE_URL}${path}`, {
    method,
    headers: finalHeaders,
    body: body != null ? JSON.stringify(body) : undefined,
    signal
  });

  if (!response.ok) {
    // A delayed response from a previous identity must not stop the current Windows worker.
    if (response.status === 401 && token && getAuthToken() === token) {
      useAuthStore.getState().clearAuth();
      // ProtectedAppShell routes phones to sign-in without destroying the vault update in progress.
      if (!host.mobile && !window.location.pathname.includes('/auth/login')) {
        window.location.href = '/auth/login';
      }
    }

    let errorMessage = 'An unexpected error occurred';
    let errorCode: string | undefined;
    let alternatives: unknown;
    
    try {
      const contentType = response.headers.get('content-type');
      if (contentType && contentType.includes('application/json')) {
        const errorData = await response.json();
        alternatives = errorData?.alternatives;
        if (typeof errorData?.code === 'string' && /^[a-z0-9_]{1,64}$/.test(errorData.code))
          errorCode = errorData.code;
        // Backend returns errors in { Error: "message" } format
        if (errorData && typeof errorData.error === 'string') {
          // Also check lowercase 'error' for consistency
          errorMessage = errorData.error;
        } else if (typeof errorData === 'string') {
          errorMessage = errorData;
        }
      } else {
        const errorText = await response.text();
        if (errorText) {
          errorMessage = errorText;
        }
      }
    } catch {
      // If parsing fails, use a generic message
      errorMessage = `Request failed with status ${response.status}`;
    }
    
    throw new ApiRequestError(errorMessage, response.status, errorCode, alternatives);
  }

  if (response.status === 204) {
    return undefined as TResponse;
  }

  const contentLength = response.headers.get('content-length');
  const contentType = response.headers.get('content-type');

  // Handle responses with no body or non-JSON content type
  if (contentLength === '0' || (contentType && !contentType.includes('application/json'))) {
    return undefined as TResponse;
  }

  // Try to parse JSON, but handle empty bodies gracefully
  const text = await response.text();
  if (!text || text.trim().length === 0) {
    return undefined as TResponse;
  }

  return JSON.parse(text) as TResponse;
}
