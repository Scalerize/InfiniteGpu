import { useMutation } from "@tanstack/react-query";
import { useState } from "react";
import { apiRequest } from "../../shared/utils/apiClient";

export function DeleteAccountRequest() {
  const [confirming, setConfirming] = useState(false);
  const request = useMutation({
    mutationFn: () => apiRequest<{ id: string }>("/api/account/deletion-requests", { method: "POST", body: {} }),
    retry: false,
  });
  const button = "rounded-lg px-3 py-2 text-sm font-medium disabled:opacity-60";
  return (
    <section className="mt-6 max-w-4xl rounded-2xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900 sm:p-7">
      <h2 className="text-lg font-semibold text-slate-900 dark:text-slate-100">Account</h2>
      {request.isSuccess ? (
        <p role="status" className="mt-2 text-sm">Request received. Your account stays active while we review it.</p>
      ) : confirming ? (
        <div className="mt-2 space-y-3 text-sm">
          <p>Request deletion of your account and its data on all devices? We may need to verify your identity and keep required financial records.</p>
          {request.isError && <p role="alert">Couldn’t send your request. Try again.</p>}
          <div className="flex flex-wrap gap-2">
            <button type="button" className={button + " border border-slate-300 dark:border-slate-700"}
              disabled={request.isPending} onClick={() => { request.reset(); setConfirming(false); }}>Cancel</button>
            <button type="button" className={button + " bg-red-700 text-white hover:bg-red-800"}
              disabled={request.isPending} onClick={() => request.mutate()}>
              {request.isPending ? "Sending…" : "Request deletion"}
            </button>
          </div>
        </div>
      ) : (
        <button type="button" className={button + " -ml-3 text-red-700 hover:underline dark:text-red-300"}
          onClick={() => setConfirming(true)}>Delete account</button>
      )}
    </section>
  );
}
