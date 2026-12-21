import { useState } from "react";
import { Check, Copy } from "lucide-react";
import { textButton } from "./request/formStyles";

interface PayloadProps {
  text: string;
  label: string;
  expanded?: boolean;
}

export function Payload({ text, label, expanded = false }: PayloadProps) {
  const [lastCopy, setLastCopy] = useState<{ text: string; ok: boolean }>();
  const copied = lastCopy?.text === text ? (lastCopy.ok ? "ok" : "failed") : "idle";
  const block = (
    <div className="min-w-0 space-y-2 rounded-lg bg-slate-50 p-3 dark:bg-slate-800">
      {text ? <>
        <pre className="max-h-60 select-text overflow-y-auto whitespace-pre-wrap text-sm text-slate-800 [overflow-wrap:anywhere] dark:text-slate-100">{text}</pre>
        {!text.trim() && <p className="text-xs text-slate-500 dark:text-slate-300">Whitespace only</p>}
        <button type="button" className={textButton}
          onClick={async () => {
            try {
              await navigator.clipboard.writeText(text);
              setLastCopy({ text, ok: true });
            } catch { setLastCopy({ text, ok: false }); }
          }}>
          {copied === "ok" ? <Check className="h-3.5 w-3.5" /> : <Copy className="h-3.5 w-3.5" />}
          {copied === "failed" ? "Select the text to copy it manually" : copied === "ok" ? "Copied" : "Copy"}
        </button>
      </> : <p className="text-sm text-slate-500 dark:text-slate-300">No text was generated.</p>}
    </div>
  );
  if (expanded) return (
    <div className="space-y-2">
      <h3 className="font-semibold text-slate-800 dark:text-slate-100">{label}</h3>
      {block}
    </div>
  );
  return (
    <details className="max-w-80">
      <summary className="cursor-pointer text-xs font-medium text-indigo-600 [overflow-wrap:anywhere] dark:text-indigo-400">{label}</summary>
      {block}
    </details>
  );
}
