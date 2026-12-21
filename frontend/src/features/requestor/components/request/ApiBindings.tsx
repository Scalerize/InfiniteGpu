import { Message } from "../../../../shared/components/Message";
import { useMutation } from "@tanstack/react-query";
import { Check, Copy, ExternalLink } from "lucide-react";
import { getApiKey } from "../../../auth/api";
import { useAuthStore } from "../../../auth/stores/authStore";
import { hintStyle, textButton } from "./formStyles";

export function ApiBindings({ profile = false }: { profile?: boolean }) {
  const copy = useMutation({
    mutationFn: async () => {
      const session = useAuthStore.getState();
      if (!session.user || !session.token) throw new Error();
      const key = await getApiKey();
      const current = useAuthStore.getState();
      if (!key || current.user?.id !== session.user.id || current.token !== session.token) throw new Error();
      await navigator.clipboard.writeText(key);
    },
    retry: false,
    gcTime: 0,
    networkMode: "always",
  });
  return (
    <div className="space-y-2">
      {profile && <h3 className="text-sm font-semibold text-slate-800 dark:text-slate-100">API access</h3>}
      <p className={hintStyle}>
        {profile ? "Use the OpenAI SDK or send inputs to an ONNX task. Anyone with your key can spend your balance."
          : "Send input values with the task ID after creating the request. Keep your API key private."}
      </p>
      <div className="flex flex-wrap gap-4">
        <button type="button" className={textButton} onClick={() => copy.mutate()} disabled={copy.isPending} aria-live="polite">
          {copy.isSuccess ? <Check className="h-4 w-4" /> : <Copy className="h-4 w-4" />}
          {copy.isSuccess ? "Key copied" : copy.isPending ? "Copying…" : "Copy API key"}
        </button>
        <a href="https://www.infinite-gpu.scalerize.fr/public-inference-api.html" className={textButton}
          target="_blank" rel="noopener noreferrer">
          <ExternalLink className="h-4 w-4" />
          API documentation
        </a>
      </div>
      {copy.isError && <Message variant="danger">
        Couldn’t copy the key. Check your connection and clipboard access.
      </Message>}
    </div>
  );
}
