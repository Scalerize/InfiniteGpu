import { lazy, useEffect } from 'react';
import {
  BrowserRouter as Router,
  Routes,
  Route,
  Navigate
} from 'react-router-dom';
import { ProtectedAppShell } from './shared/layout/ProtectedAppShell';
import { UpdatePrompt } from './shared/components/UpdatePrompt';
import { LoadingText } from './shared/components/LoadingText';
import { RouteContent } from './shared/layout/RouteContent';
import { DashboardPage } from './pages/DashboardPage';
import { host } from './shared/host';
import { DesktopBridge } from './shared/services/DesktopBridge';

const LoginPage = lazy(() => import('./features/auth/components/LoginPage').then(m => ({ default: m.LoginPage })));
const RegisterPage = lazy(() => import('./features/auth/components/RegisterPage').then(m => ({ default: m.RegisterPage })));
const ForgotPasswordPage = lazy(() => import('./features/auth/components/ForgotPasswordPage').then(m => ({ default: m.ForgotPasswordPage })));
const ResetPasswordPage = lazy(() => import('./features/auth/components/ResetPasswordPage').then(m => ({ default: m.ResetPasswordPage })));
const TasksPage = lazy(() => import('./pages/TasksPage').then(m => ({ default: m.TasksPage })));
const RequestsPage = lazy(() => import('./pages/RequestsPage').then(m => ({ default: m.RequestsPage })));
const StudioPage = lazy(() => import("./pages/StudioPage"));
const AccessPage = lazy(() => import('./pages/AccessPage').then(m => ({ default: m.AccessPage })));
const SettingsPage = lazy(() => import('./pages/SettingsPage').then(m => ({ default: m.SettingsPage })));
const FinancePage = lazy(() => import('./pages/FinancePage').then(m => ({ default: m.FinancePage })));

function WebsiteRedirect() {
  useEffect(() => { window.location.replace('https://www.infinite-gpu.scalerize.fr/'); }, []);
  return <LoadingText className="p-6">Opening InfiniteGPU…</LoadingText>;
}

function App() {
  const desktop = DesktopBridge.isAvailable();
  return (
    <Router>
      <div className="flex h-dvh flex-col bg-slate-100 text-slate-900 dark:bg-slate-950 dark:text-slate-100">
        <div className="min-h-0 flex-1 overflow-auto">
          <Routes>
            <Route element={<RouteContent />}>
              {desktop && <Route path="/auth/login" element={<LoginPage />} />}
              {desktop && <Route path="/auth/register" element={<RegisterPage />} />}
              <Route path="/auth/forgot-password" element={<ForgotPasswordPage />} />
              <Route path="/auth/reset-password" element={<ResetPasswordPage />} />
              <Route path="/reset-password" element={<ResetPasswordPage />} />
            </Route>
            {desktop && <Route element={<ProtectedAppShell />}>
              <Route index element={<DashboardPage />} />
              <Route element={<RouteContent />}>
                <Route path="tasks" element={<TasksPage />} />
                <Route path="requests" element={<RequestsPage />} />
                <Route path="studio" element={<StudioPage />} />
                <Route path="studio/:studioId" element={<StudioPage />} />
                <Route path="studio/:studioId/conversations/:threadId" element={<StudioPage />} />
                <Route path="api-access" element={<AccessPage />} />
                <Route path="settings" element={<SettingsPage />} />
                <Route path="finance" element={<FinancePage />} />
              </Route>
            </Route>}
            <Route path="*" element={desktop ? <Navigate to="/" replace /> : <WebsiteRedirect />} />
          </Routes>
        </div>
        {desktop && host.desktopUpdates && <UpdatePrompt />}
      </div>
    </Router>
  );
}

export default App;
