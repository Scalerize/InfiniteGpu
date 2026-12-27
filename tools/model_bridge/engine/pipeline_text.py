"""Use the installed pipeline's own tokenizer and identify its numeric text boundary."""

from __future__ import annotations

import inspect
from dataclasses import dataclass

import torch

from .contract import TensorInput, require


@dataclass(frozen=True)
class TextPorts:
    values: dict[str, list[int]]
    masking: tuple[bool, ...]

    def specs(self) -> list[TensorInput]:
        return [TensorInput(key, "int64", (1, len(ids))) for key, ids in self.values.items()]

    def encode(self, encoder, arguments: dict, index: int):
        prefix = "negative_" if index else ""
        ids, mask = arguments[prefix + "input_ids"], arguments.get(prefix + "attention_mask")
        hidden = encoder(input_ids=ids, attention_mask=mask).last_hidden_state
        if self.masking[index]:
            return torch.where(mask.bool().unsqueeze(-1), hidden, 0)
        return hidden


def prepare(pipe, profile: dict) -> TextPorts:
    """Observe actual token IDs without ever executing an unbound encoder.

    A deterministic test matrix reveals whether the pipeline passes through
    the final hidden state or zeroes padding. Reject other conditioning
    transforms instead of silently substituting one of those two semantics.
    """
    from transformers.modeling_outputs import BaseModelOutput

    encoder = getattr(pipe, "text_encoder", None)
    method = getattr(pipe, "encode_prompt", None)
    require(callable(method) and isinstance(encoder, torch.nn.Module), "unsupported_model")
    guided = profile["guidance_scale"] > 1
    params = inspect.signature(method).parameters
    native_length = getattr(getattr(pipe, "tokenizer", None), "model_max_length", None)
    length = profile.get("max_sequence_length", native_length)
    require(type(length) is int and 1 <= length <= 512, "invalid_signature")
    arguments = {"prompt": profile["prompt"], "negative_prompt": profile["negative_prompt"],
                 "do_classifier_free_guidance": guided,
                 "device": torch.device("cpu")}
    if "max_sequence_length" in params:
        arguments["max_sequence_length"] = length
    else:
        require(length == native_length, "invalid_signature")
    if "num_images_per_prompt" in params:
        arguments["num_images_per_prompt"] = 1
    require(arguments.keys() <= params.keys(), "unsupported_model")
    signature = inspect.signature(encoder.forward)
    vocabulary = getattr(encoder.config, "vocab_size", None)
    require(type(vocabulary) is int and vocabulary > 0, "unsupported_model")
    tokens = {}
    observations = []

    def observe(*args, **kwargs):
        bound = signature.bind(*args, **kwargs).arguments
        require(set(bound) == {"input_ids", "attention_mask"} and len(observations) < 2, "unsupported_model")
        ids, mask = bound["input_ids"], bound["attention_mask"]
        require(mask is not None or "num_frames" not in profile, "unsupported_model")
        require(all(isinstance(t, torch.Tensor) and tuple(t.shape) == (1, length)
                    and t.dtype == torch.int64 and t.device.type == "cpu"
                    for t in ((ids, mask) if mask is not None else (ids,))),
                "invalid_signature")
        require(bool(((ids >= 0) & (ids < vocabulary)).all()), "invalid_signature")
        prefix = "negative_" if observations else ""
        tokens[prefix + "input_ids"] = ids[0].tolist()
        if mask is not None:
            require(bool(((mask == 0) | (mask == 1)).all()), "invalid_signature")
            tokens[prefix + "attention_mask"] = mask[0].tolist()
        signal = torch.arange(1, 1 + length * 3, dtype=torch.float32).reshape(1, length, 3)
        if observations:
            signal = -signal
        signal = signal.to(encoder.dtype)
        observations.append((signal, mask))
        return BaseModelOutput(last_hidden_state=signal)

    # Preserve wrappers that may already be bound to the instance. No
    # replacement remains on the encoder when numerical capture starts.
    prior = vars(encoder).get("forward")
    encoder.forward = observe
    try:
        embeddings = method(**arguments)
    finally:
        if prior is None:
            del encoder.forward
        else:
            encoder.forward = prior
    require(type(embeddings) in (list, tuple) and len(embeddings) == 2 and
            len(observations) == (2 if guided else 1), "unsupported_model")
    if not guided:
        require(embeddings[1] is None, "unsupported_model")
    masks = []
    for (signal, mask), actual in zip(observations, embeddings[:len(observations)], strict=True):
        require(isinstance(actual, torch.Tensor) and signal.dtype == actual.dtype, "unsupported_model")
        zeroed = mask is not None and torch.equal(actual, torch.where(mask.bool().unsqueeze(-1), signal, 0))
        require(zeroed or torch.equal(actual, signal), "unsupported_model")
        masks.append(zeroed)
    return TextPorts(tokens, tuple(masks))
