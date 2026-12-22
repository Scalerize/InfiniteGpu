import { useEffect, useState } from "react";
import { firstTrainingArray, readSampleCount } from "./trainingQuote";
import type { RequestDraft } from "./requestDraft";

export function useTrainingSamples(draft: RequestDraft) {
  const file = draft.mode === "training" && draft.source === "onnx" ? firstTrainingArray(draft.onnx) : null;
  const [result, setResult] = useState<{ file: File; count?: number }>();
  useEffect(() => {
    if (!file) return;
    let active = true;
    void readSampleCount(file).then(count => {
      if (active) setResult({ file, count });
    });
    return () => { active = false; };
  }, [file]);
  // A replaced file can have exactly the same name and size.
  return {
    loading: !!file && file !== result?.file,
    count: file && file === result?.file ? result.count : undefined,
    name: file?.name,
  };
}
