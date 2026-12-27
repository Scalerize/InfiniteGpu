"""Regenerate the fixed numerical oracle with diffusers 0.43 and PyTorch CPU.
No Hub access, model directory, tokenizer or weights are needed."""
import json
from pathlib import Path

import torch
from diffusers import DDIMScheduler, EulerDiscreteScheduler, PNDMScheduler


@torch.no_grad()
def simulate(scheduler, settings):
    sample = torch.tensor([-1.25, 0.375, 0.75, 2.0625])
    schedule = scheduler(num_train_timesteps=53, **settings)
    schedule.set_timesteps(7)
    sample = sample * schedule.init_noise_sigma
    for step in schedule.timesteps:
        model_input = schedule.scale_model_input(sample, step)
        prediction = model_input * 0.31 + step.float() * 0.002 - 0.12
        sample = schedule.step(prediction, step, sample).prev_sample
    return dict(config={"_class_name": scheduler.__name__, "num_train_timesteps": 53, **settings},
                times=schedule.timesteps.tolist(), final=sample.tolist())


if __name__ == "__main__":
    torch.set_num_threads(1)
    cases = [
        simulate(DDIMScheduler, {}),
        simulate(DDIMScheduler, dict(steps_offset=1, beta_schedule="scaled_linear", clip_sample=False,
                                     set_alpha_to_one=False, beta_start=0.00085, beta_end=0.012)),
        simulate(DDIMScheduler, dict(timestep_spacing="linspace", clip_sample_range=0.65)),
        simulate(DDIMScheduler, dict(prediction_type="v_prediction", rescale_betas_zero_snr=True,
                                     timestep_spacing="trailing")),
        simulate(DDIMScheduler, dict(prediction_type="sample", trained_betas=[0.0002 * (i + 1) for i in range(53)])),
        simulate(DDIMScheduler, dict(prediction_type="v_prediction", beta_schedule="squaredcos_cap_v2",
                                     timestep_spacing="linspace")),
        simulate(EulerDiscreteScheduler, {}),
        simulate(EulerDiscreteScheduler, dict(prediction_type="v_prediction", use_karras_sigmas=True)),
        simulate(EulerDiscreteScheduler, dict(prediction_type="sample", timestep_spacing="leading",
                                              final_sigmas_type="sigma_min")),
        simulate(PNDMScheduler, dict(skip_prk_steps=True)),
    ]
    destination = Path(__file__).parent / "Fixtures" / "NoiseReference.json"
    destination.write_text("[\n" + ",\n".join(json.dumps(case, allow_nan=False) for case in cases) + "\n]\n",
                           encoding="utf-8", newline="\n")
    print(f"Generated {len(cases)} trajectories ({destination.stat().st_size} bytes)")
