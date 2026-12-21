import { Link } from "react-router-dom";
import { DesktopBridge } from "../../../shared/services/DesktopBridge";

export function RecoveryHint() {
  if (!DesktopBridge.isAvailable()) {
    return <>Sign in from the <a href="https://www.infinite-gpu.scalerize.fr/#download"
      className="font-semibold text-indigo-600 hover:text-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300">
      InfiniteGPU Windows app
    </a>.</>;
  }
  return <>Remember your password?{' '}
    <Link to="/auth/login" className="font-semibold text-indigo-600 hover:text-indigo-500 dark:text-indigo-400 dark:hover:text-indigo-300">
      Sign in
    </Link>
  </>;
}
