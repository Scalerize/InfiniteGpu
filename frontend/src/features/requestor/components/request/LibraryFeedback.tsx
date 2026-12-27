import type { CaptureDiagnostic } from "../../captureDiagnostic";
import { weightNames } from "../../trainingWeights";
import { Advanced } from "./Fields";

export function LibraryFeedback({ diagnostic, parameters }: {
  diagnostic: CaptureDiagnostic;
  parameters?: string;
}) {
  const { required, optional, invalidParameters } = diagnostic;
  if (invalidParameters?.length) {
    const names = weightNames(parameters);
    if (invalidParameters.some(i => i >= names.length)) return null;
    return <ul className="mt-2 list-inside list-disc [overflow-wrap:anywhere]">
      {invalidParameters.map(i => <li key={i}><code>{names[i]}</code></li>)}
    </ul>;
  }
  if (!required && !optional) return null;
  return <div className="mt-2 space-y-2 [overflow-wrap:anywhere]">
    {!!required?.length && <p>Required inputs · <code>{required.join(", ")}</code></p>}
    {!!optional?.length && <Advanced label="Optional arguments">
      <code>{optional.join(", ")}</code>
    </Advanced>}
  </div>;
}
