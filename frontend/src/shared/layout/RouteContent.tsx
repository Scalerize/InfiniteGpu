import { Message } from "../components/Message";
import { LoadingText } from "../components/LoadingText";
import { Component, Suspense, type ReactNode } from "react";
import { Outlet, useLocation } from "react-router-dom";

// Keep navigation available if an updated deployment retired a lazily loaded page.
class PageBoundary extends Component<{ children: ReactNode }> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  render() {
    if (!this.state.failed) return this.props.children;
    return (
      <Message variant="danger" className="m-4">
        <p>Couldn’t open this page. Check your connection or reload the app to get the latest version.</p>
        <button type="button" className="mt-2 font-semibold underline underline-offset-2"
          onClick={() => window.location.reload()}>Reload app</button>
      </Message>
    );
  }
}

export function RouteContent() {
  const { pathname } = useLocation();
  return (
    <PageBoundary key={pathname}>
      <Suspense fallback={<LoadingText className="p-6">Loading…</LoadingText>}>
        <Outlet />
      </Suspense>
    </PageBoundary>
  );
}
