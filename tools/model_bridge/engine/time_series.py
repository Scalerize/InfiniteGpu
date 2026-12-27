"""Infer deterministic forecast signatures from installed tensor declarations."""

from __future__ import annotations

import inspect
from collections.abc import Sequence
from dataclasses import replace
from typing import get_args, get_origin

import torch

from .contract import Dimension, Forecast, Limits, MIB, Request, TensorInput, byte_count, require
from .tensors import read_inputs

SEQUENCE_OUTPUTS = ("mean_predictions", "full_predictions")
TENSOR_OUTPUTS = ("prediction_outputs",)


def _size(value, maximum):
    require(type(value) is int and 0 < value <= maximum, "invalid_signature")
    return value


def _sequence(annotation):
    if isinstance(annotation, str):
        # An installed library can postpone evaluation of annotations. There
        # is deliberately no eval(), ForwardRef or get_type_hints() here.
        annotation = annotation.replace("typing.", "").replace(" ", "")
        return annotation in ("Sequence[torch.Tensor]", "list[torch.Tensor]")
    return get_origin(annotation) in (list, tuple, Sequence) and get_args(annotation) == (torch.Tensor,)


def sequence_signature(config, request: Request, limits: Limits):
    patch = _size(getattr(config, "patch_length", None), 1024)
    maximum = _size(getattr(config, "context_length", None), 1 << 20)
    horizon = _size(getattr(config, "horizon_length", None), 8192)
    quantiles = getattr(config, "quantiles", None)
    require(isinstance(quantiles, (list, tuple)) and 0 < len(quantiles) <= 128, "invalid_signature")
    # Keep one full horizon in the declared context and bound the number
    # of unrolled running-statistics updates. The official conversion example
    # uses forecast_context_len=1024 for the full-size original checkpoint.
    context = min(1024, 32 * patch, maximum - horizon) // patch * patch
    require(context >= 4, "invalid_signature")
    require((len(quantiles) + 2) * horizon * 4 <= limits.output_mib * MIB, "limit_exceeded")
    # A sequence of 1-D tensors has two distinct notions of length. Fix the
    # list arity to one. Keep the observations symbolic on the library's
    # padding branch and never silently truncate a user's time series.
    spec = TensorInput("past_values", "float32", ("steps",))
    tree = {"past_values": {"list": ["past_values"]}}
    if request.inputs:
        # Preserve the declared call, bounds, concrete example and files.
        # A manual profile can reduce the padded context but cannot extend
        # the certified domain, override outputs or add another history.
        length = request.constants.get("forecast_context_len")
        steps = request.dimensions.get("steps")
        require(request.constants.keys() == {"forecast_context_len"}
                and type(length) is int and 4 <= length <= context and length % patch == 0
                and len(request.inputs) == 1 and request.inputs[0].value() == spec.value()
                and request.input_tree == tree and not request.positional
                and not request.relations and not request.output_paths
                and request.outputs == SEQUENCE_OUTPUTS
                and request.dimensions.keys() == {"steps"}
                and steps.minimum == 1 and steps.maximum == length - 1, "invalid_forecast")
        return replace(request, forecast=Forecast("sequence", length, horizon, len(quantiles) + 1))
    limits_by_axis = {"steps": Dimension(1, context - 1, min(context - 1, 3 * patch))}
    return replace(request, inputs=(spec,), outputs=SEQUENCE_OUTPUTS, dimensions=limits_by_axis,
                   constants={"forecast_context_len": context},
                   input_tree=tree,
                   forecast=Forecast("sequence", context, horizon, len(quantiles) + 1))


def _tensor_profile(model, config, request: Request, limits: Limits, external):
    # Probabilistic models can expose a distribution or encoder states from
    # forward() and require a separate sampling policy to forecast.
    require(getattr(config, "loss", None) == "mse" and not getattr(model, "distribution_output", None)
            and getattr(config, "prediction_channel_indices", None) is None, "invalid_signature")
    context = _size(getattr(config, "context_length", None), 1 << 20)
    horizon = _size(getattr(config, "prediction_length", None), 8192)
    channels = _size(getattr(config, "num_input_channels", None), 4096)
    dtypes = {weight.dtype for weight in external.values() if weight.dtype in {"float32", "float16", "bfloat16"}}
    require(len(dtypes) <= 1, "invalid_signature")
    dtype = next(iter(dtypes)) if dtypes else str(model.dtype).removeprefix("torch.")
    require(dtype in ("float32", "float16", "bfloat16"), "invalid_signature")
    require(byte_count(dtype, (32, context, channels)) <= limits.input_mib * MIB
            and byte_count(dtype, (32, horizon, channels)) <= limits.output_mib * MIB, "limit_exceeded")
    spec = TensorInput("past_values", dtype, ("batch", context, channels))
    return replace(request, inputs=(spec,), outputs=TENSOR_OUTPUTS, dimensions={"batch": Dimension(1, 32, 2)},
                   forecast=Forecast("tensor", context, horizon, channels))


def inputs(model, request: Request, limits: Limits, external, signature):
    require(not (request.training or request.constants or request.outputs or request.positional
                 or request.source.processor or request.source.adapters), "invalid_signature")
    require("future_values" in signature and all(
        key == "past_values" or p.default is not inspect.Parameter.empty
        or p.kind in (p.VAR_KEYWORD, p.VAR_POSITIONAL) for key, p in signature.items()), "invalid_signature")
    if _sequence(signature["past_values"].annotation):
        require("forecast_context_len" in signature, "invalid_signature")
        profile = sequence_signature(model.config, request, limits)
    else:
        profile = _tensor_profile(model, model.config, request, limits, external)
    return profile, read_inputs(profile, limits)


def evidence(profile: Forecast, outputs: list[dict], input_dtype: str) -> dict:
    if profile.layout == "sequence":
        expected = SEQUENCE_OUTPUTS
        shapes = ([1, profile.horizon], [1, profile.horizon, profile.width])
    else:
        expected = TENSOR_OUTPUTS
        shapes = (["batch", profile.horizon, profile.width],)
    require(tuple(o["name"] for o in outputs) == expected
            and tuple(o["shape"] for o in outputs) == shapes
            and all(o["dtype"] == input_dtype for o in outputs), "shape_mismatch")
    return {"version": 1, "layout": profile.layout, "context": profile.context, "horizon": profile.horizon}
