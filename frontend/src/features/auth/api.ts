import { apiRequest } from '../../shared/utils/apiClient';
import { recaptchaHeaders } from './recaptcha';

interface AuthTokenResponse {
  token?: string;
}

export interface LoginRequest {
  email: string;
  password: string;
}

export interface RegisterRequest {
  userName: string;
  email: string;
  password: string;
  subscribeToNewsletter: boolean;
  acquisitionCode?: string;
}

const ensureToken = (context: 'login' | 'register', response: AuthTokenResponse) => {
  if (typeof response.token !== 'string' || response.token.length === 0) {
    throw new Error(`Auth ${context} response did not include a token.`);
  }

  return response.token;
};

export const login = async ({ email, password }: LoginRequest): Promise<string> => {
  const response = await apiRequest<AuthTokenResponse, LoginRequest>('/api/auth/login', {
    method: 'POST',
    headers: await recaptchaHeaders('login'),
    body: { email, password },
    authenticated: false
  });

  return ensureToken('login', response);
};

export interface RegistrationTicket {
  challengeId: string;
  resendSeconds: number;
}

export interface ConfirmRegistration {
  account: RegisterRequest;
  challengeId: string;
  code: string;
}

export const requestCode = async (payload: RegisterRequest): Promise<RegistrationTicket> => {
  const response = await apiRequest<RegistrationTicket, RegisterRequest>('/api/auth/register', {
    method: 'POST',
    headers: await recaptchaHeaders('register'),
    body: payload,
    authenticated: false
  });
  if (!response || !/^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(response.challengeId) ||
      !Number.isInteger(response.resendSeconds) || response.resendSeconds < 1 || response.resendSeconds > 180) {
    throw new Error('Couldn’t send the code. Try again later.');
  }
  return response;
};

export const confirmRegistration = async (payload: ConfirmRegistration): Promise<string> => {
  const response = await apiRequest<AuthTokenResponse, ConfirmRegistration>('/api/auth/register/confirm', {
    method: 'POST',
    body: payload,
    authenticated: false
  });

  return ensureToken('register', response);
};

export interface ForgotPasswordRequest {
  email: string;
}

export const forgotPassword = async (payload: ForgotPasswordRequest): Promise<void> => {
  await apiRequest<void, ForgotPasswordRequest>('/api/auth/forgot-password', {
    method: 'POST',
    body: payload,
    authenticated: false
  });
};

export interface ResetPasswordRequest {
  email: string;
  token: string;
  newPassword: string;
}

export const resetPassword = async (payload: ResetPasswordRequest): Promise<void> => {
  await apiRequest<void, ResetPasswordRequest>('/api/auth/reset-password', {
    method: 'POST',
    body: payload,
    authenticated: false
  });
};

export interface UpdateProfileRequest {
  firstName: string;
  lastName: string;
}

export interface UpdateProfileResponse {
  id: string;
  firstName?: string;
  lastName?: string;
  email?: string;
}

export const updateProfile = async (payload: UpdateProfileRequest): Promise<UpdateProfileResponse> => {
  return apiRequest<UpdateProfileResponse, UpdateProfileRequest>('/api/auth/user', {
    method: 'PUT',
    body: payload,
    authenticated: true
  });
};
