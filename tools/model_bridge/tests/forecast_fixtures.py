"""Tiny offline forecasts with independent eager oracles and physical layouts.

The historical checkpoint is written from concrete module objects. No loader
conversion, Hub or published checkpoint is used to create its expected values.
"""

from __future__ import annotations

import os
import shutil
import sys
import tempfile
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from safetensors.torch import save_file
import torch

from fixtures import expected, header_snapshot, save
from forecast_headers import verify as verify_headers
from interop import compare, session
from test_interop import capture

CASES = ("original", "sequence", "tensor", "mixer", "manual")
CONTEXT = 56
MANUAL_CONTEXT = 32
HORIZON = 8
CHANNELS = 2


def model_for(case: str):
    torch.manual_seed(173)
    if case in ("original", "manual", "sequence"):
        from transformers import TimesFm2_5Config, TimesFm2_5ModelForPrediction
        config = TimesFm2_5Config(
            context_length=64, horizon_length=HORIZON, output_quantile_len=16, patch_length=8,
            num_hidden_layers=2, hidden_size=16, intermediate_size=24, head_dim=8,
            num_attention_heads=2, num_key_value_heads=2, max_position_embeddings=64,
            rms_norm_eps=1e-6,
        )
        cls = TimesFm2_5ModelForPrediction
    elif case == "tensor":
        from transformers import PatchTSTConfig, PatchTSTForPrediction
        config = PatchTSTConfig(
            context_length=16, prediction_length=4, patch_length=4, patch_stride=4,
            num_hidden_layers=1, d_model=8, ffn_dim=16, num_attention_heads=2,
            num_input_channels=CHANNELS, norm_type="layernorm",
        )
        cls = PatchTSTForPrediction
    elif case == "mixer":
        from transformers import PatchTSMixerConfig, PatchTSMixerForPrediction
        config = PatchTSMixerConfig(context_length=12, prediction_length=3, patch_length=3,
                                    patch_stride=3, num_input_channels=1, num_layers=2, d_model=8)
        cls = PatchTSMixerForPrediction
    else:
        raise ValueError(case)
    config._attn_implementation = "eager"
    model = cls(config).eval()
    if case in ("original", "sequence"):
        # Distinguish Q/K/V rows, normalization and feed-forward projections
        # even when the library initializes several learned scales identically.
        generator = torch.Generator().manual_seed(704)
        with torch.no_grad():
            for key, parameter in model.named_parameters():
                if "norm" in key or key.endswith(".scaling"):
                    parameter.uniform_(.8, 1.2, generator=generator)
                else:
                    parameter.normal_(0, .08, generator=generator)
    return model


def original_weights(model) -> dict:
    """Inverse fixture writer, independent of production key normalization."""
    state = {}

    def add(key, *values):
        assert key not in state
        state[key] = torch.cat([value.detach() for value in values], dim=0).contiguous()

    for name, block in (("tokenizer", model.model.input_ff_layer),
                        ("output_projection_point", model.output_projection_point),
                        ("output_projection_quantiles", model.output_projection_quantiles)):
        for label, projection in (("hidden", block.input_layer), ("output", block.output_layer),
                                  ("residual", block.residual_layer)):
            add(f"{name}.{label}_layer.weight", projection.weight)
            if projection.bias is not None:
                add(f"{name}.{label}_layer.bias", projection.bias)

    for index, layer in enumerate(model.model.layers):
        prefix = f"stacked_xf.{index}."
        attention = layer.self_attn
        add(prefix + "attn.qkv_proj.weight", attention.q_proj.weight, attention.k_proj.weight,
            attention.v_proj.weight)
        add(prefix + "attn.out.weight", attention.o_proj.weight)
        add(prefix + "attn.query_ln.scale", attention.q_norm.weight)
        add(prefix + "attn.key_ln.scale", attention.k_norm.weight)
        add(prefix + "attn.per_dim_scale.per_dim_scale", attention.scaling)
        add(prefix + "ff0.weight", layer.mlp.fc1.weight)
        add(prefix + "ff1.weight", layer.mlp.fc2.weight)
        add(prefix + "pre_attn_ln.scale", layer.input_layernorm.weight)
        add(prefix + "post_attn_ln.scale", layer.post_attention_layernorm.weight)
        add(prefix + "pre_ff_ln.scale", layer.pre_feedforward_layernorm.weight)
        add(prefix + "post_ff_ln.scale", layer.post_feedforward_layernorm.weight)
    assert sum(t.numel() for t in state.values()) == sum(t.numel() for t in model.parameters())
    return state


def original_config(model) -> dict:
    config = model.config
    fields = ("context_length", "head_dim", "hidden_size", "horizon_length", "intermediate_size",
              "num_attention_heads", "num_hidden_layers", "patch_length", "quantiles", "rms_norm_eps")
    return {key: getattr(config, key) for key in fields} | {
        "model_type": "timesfm", "architectures": ["TimesFmModelForPrediction"],
        "quantile_horizon_length": config.output_quantile_len, "torch_compile": False,
    }


def context(case: str) -> int:
    return MANUAL_CONTEXT if case == "manual" else CONTEXT


def examples(case: str, config):
    if case in ("original", "manual", "sequence"):
        # Exercise the almost full, singleton, constant and non-negative paths.
        yield torch.linspace(-1.5, 2, 23).sin()
        yield torch.tensor([4.75])
        yield torch.arange(context(case) - 1, dtype=torch.float32).cos().abs() + .5
        yield torch.full((17,), 3.25)
        yield torch.zeros(2)
    else:
        generator = torch.Generator().manual_seed(55)
        for batch in (3, 1, 5):
            yield torch.randn(batch, config.context_length, config.num_input_channels, generator=generator)


def prepare(root: Path, case: str):
    root.mkdir()
    model = model_for(case)
    storage = root / "reference"
    if case in ("original", "manual"):
        storage.mkdir()
        save(storage / "config.json", original_config(model))
        save_file(original_weights(model), storage / "model.safetensors", metadata={"format": "pt"})
    else:
        model.save_pretrained(storage, safe_serialization=True)
    headers = header_snapshot(storage, root / "snapshot")
    source = {"kind": "transformers", "path": "snapshot", "task": "auto",
              "revision": f"a{CASES.index(case) + 1}" * 20, "externalWeights": headers}
    request = {"version": 1, "source": source}
    if case == "manual":
        request.update({
            "inputs": [{"name": "past_values", "dtype": "float32", "shape": ["steps"]}],
            "inputTree": {"past_values": {"list": ["past_values"]}},
            "dimensions": {"steps": {"min": 1, "max": MANUAL_CONTEXT - 1, "example": 17}},
            "outputs": ["mean_predictions", "full_predictions"],
            "constants": {"forecast_context_len": MANUAL_CONTEXT},
        })
    save(root / "request.json", request)
    return model


def oracle(model, case: str, x: torch.Tensor):
    if case in ("original", "manual", "sequence"):
        result = model(past_values=[x], forecast_context_len=context(case), return_dict=True)
        assert tuple(result.mean_predictions.shape) == (1, HORIZON)
        assert tuple(result.full_predictions.shape) == (1, HORIZON, 10)
        torch.testing.assert_close(result.mean_predictions, result.full_predictions[..., 5], rtol=0, atol=0)
        return {"mean_predictions": result.mean_predictions, "full_predictions": result.full_predictions}
    result = model(past_values=x, return_dict=True)
    assert tuple(result.prediction_outputs.shape) == (x.shape[0], model.config.prediction_length, x.shape[-1])
    return {"prediction_outputs": result.prediction_outputs}


def generate(root: Path, case: str):
    model = prepare(root, case)
    cases = []
    with torch.no_grad():
        for index, x in enumerate(examples(case, model.config)):
            example = root if not index else root / "cases" / f"{index:02d}"
            example.mkdir(parents=True, exist_ok=True)
            result = oracle(model, case, x)
            assert all(torch.isfinite(y).all() for y in result.values())
            np.save(example / "past_values.npy", x.numpy(), allow_pickle=False)
            expected(example, result)
            cases.append(({"past_values": x.numpy()}, result))
    proof = capture(root, "out")
    assert proof["source"]["className"] == type(model).__name__
    assert ("checkpointConversion" in proof["source"]) == (case in ("original", "manual"))
    if case in ("original", "manual"):
        result = verify_headers(root)
        assert result["logical"] == len(list(model.parameters()))
        assert result["chunks"] == model.config.num_hidden_layers
    profile = (("sequence", context(case), HORIZON) if case in ("original", "manual", "sequence")
               else ("tensor", model.config.context_length, model.config.prediction_length))
    assert proof["capture"]["timeSeries"] == {
        "version": 1, "layout": profile[0], "context": profile[1], "horizon": profile[2]}
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working) / "out"
        shutil.copytree(root / "out", folder)
        shutil.copyfile(root / "reference" / "model.safetensors", folder / "state-00000.safetensors")
        engine, _ = session(folder)
        errors = [compare(engine, data, result, atol=1e-5, rtol=2e-5) for data, result in cases]
        del engine
    save(root / "parity.json", errors)
    return proof, errors


if __name__ == "__main__":
    torch.set_num_threads(1)
    target = Path(sys.argv[1]).resolve(strict=True)
    for name in sys.argv[2:] or CASES:
        if name not in CASES:
            raise ValueError("Unknown synthetic case")
        report, values = generate(target / ("forecast-" + name), name)
        print(name, report["capture"]["timeSeries"], max(max(row.values()) for row in values), flush=True)
