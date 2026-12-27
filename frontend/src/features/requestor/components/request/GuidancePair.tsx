import { useId } from "react";
import { SelectDropdown } from "../../../../shared/components/SelectDropdown";
import { formatBytes } from "../../../../shared/utils/formatBytes";
import type { Quote } from "../../../access/contracts";
import type { Partitioning } from "../../types";
import { hintStyle, labelStyle } from "./formStyles";

type PairMode = Partitioning["guidance"];
type Choice = "sequential" | "prefer" | "require";

export function GuidancePair({ value, onChange }: { value: PairMode; onChange: (choice: PairMode) => void }) {
  const id = useId();
  return <div className="space-y-1.5">
    <label htmlFor={id} className={labelStyle}>Prompt guidance</label>
    <SelectDropdown<Choice> id={id} value={value === 2 ? "require" : value === 1 ? "prefer" : "sequential"}
      options={[
        { value: "sequential", label: "One PC per step" },
        { value: "prefer", label: "Use two PCs when faster" },
        { value: "require", label: "Require two PCs" },
      ]}
      onValueChange={choice => onChange(choice === "require" ? 2 : choice === "prefer" ? 1 : undefined)} />
    <p className={hintStyle}>{value
      ? "Two connected PCs can process the positive and negative prompts at the same time. Both need a copy of the active layers."
      : "By default, the same PC handles both prompts for each step."}
      {value === 1 && " If a suitable pair is unavailable, the step can run on one PC."}
      {value === 2 && " The run can start only with a compatible pair."}
    </p>
  </div>;
}

const reasons = {
  guidance_unavailable: "Two compatible PCs aren’t available for a direct connection.",
  guidance_not_needed: "These settings don’t need a second prompt calculation.",
  guidance_transfer_limit: "The exchange between PCs would exceed the transfer limit.",
  guidance_slow_link: "Sharing this step would take longer than running it on one PC.",
  guidance_stage_limit: "Sharing these steps would exceed the limit for this run.",
};

export function GuidanceQuote({ guidance }: { guidance: NonNullable<Quote["guidance"]> }) {
  const { diagnostic, pairedStages, payloadBytes, duplicatedWeightBytes } = guidance;
  if (!pairedStages) return <p className={hintStyle}>
    One PC will handle both prompts per step. {diagnostic && Object.hasOwn(reasons, diagnostic)
      ? reasons[diagnostic as keyof typeof reasons] : "A second PC could not be assigned."}
  </p>;
  return <p className={hintStyle}>
    Two PCs will share prompt guidance for {pairedStages.toLocaleString()} {pairedStages === 1 ? "stage" : "stages"}.
    {" "}The second PC receives the encoded negative prompt and intermediate values that can contain details of your image.
    {" "}Estimated exchange between PCs is {formatBytes(payloadBytes)}.
    {" "}The second PC needs {formatBytes(duplicatedWeightBytes)} of additional model data.
  </p>;
}
