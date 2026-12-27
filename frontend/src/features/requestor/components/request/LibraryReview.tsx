import type { ReactNode } from "react";
import { generationTasks } from "../../generation";
import type { RequestDraft } from "../../requestDraft";
import { Advanced } from "./Fields";
import { hintStyle, labelStyle } from "./formStyles";

interface Props {
  inference: RequestDraft["inference"];
  template: boolean;
  children: ReactNode;
}

export function LibraryReview({ inference, template, children }: Props) {
  const { processor, media, generation } = inference;
  const decoder = processor?.report?.decoder ?? media?.decoder;
  let overview: ReactNode;
  if (!template && processor?.report) {
    const { className, length, truncated } = processor.report;
    overview = <>
      <p className={labelStyle}>Text prepared on this PC</p>
      <p className="line-clamp-3 break-words text-sm">{processor.text}</p>
      {processor.textPair && <p className="line-clamp-3 break-words text-sm">{processor.textPair}</p>}
      <p className={hintStyle}>{length} {length === 1 ? "token" : "tokens"} · {className}</p>
      {truncated && <p role="status" className="text-sm font-medium text-amber-900 dark:text-amber-200">
        The input was shortened to fit. Go back to edit the text or the token limit.
      </p>}
    </>;
  } else if (!template && media?.className && media.file) {
    overview = <>
      <p className={labelStyle}>{media.textLength ? "File and text prepared on this PC" : "File prepared on this PC"}</p>
      <p className="break-all text-sm">{media.file.name}</p>
      {!!media.textLength && <p className="line-clamp-3 break-words text-sm">{processor?.text}</p>}
      <p className={hintStyle}>{media.className}{!!media.textLength && " · " + media.textLength + " tokens"}</p>
    </>;
  } else if (generation) {
    overview = <>
      <p className={labelStyle}>{generationTasks[generation.task]}</p>
      {!template && <p className="line-clamp-3 break-words text-sm">{generation.prompt}</p>}
      <p className={hintStyle}>
        {generation.width} × {generation.height}
        {generation.task !== "text-to-image" && <> · {generation.frames} frames</>}
        {!template && <> · Seed {generation.seed}</>}
      </p>
    </>;
  } else return <>{children}</>;

  return <div className="space-y-4">
    <div className="space-y-1.5">
      {overview}
      {!template && decoder && <p className={hintStyle}>
        Generate up to {decoder.maxNewTokens} new tokens. Open the results on this PC to read the text.
      </p>}
    </div>
    {template ? <>
      <p className={hintStyle}>Pass the model inputs with each request. The example prompt is excluded.</p>
      {children}
    </> : <Advanced label="Model inputs and execution settings">{children}</Advanced>}
  </div>;
}
