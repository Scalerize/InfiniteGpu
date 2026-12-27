"""Convert explicit KV tensors to an installed Transformers cache for one forward call."""

from __future__ import annotations

import torch
from torch.nn.functional import pad


def forward(model, kind, input_ids, attention_mask, past_key_values, use_cache):
    from transformers.cache_utils import DynamicCache, StaticCache

    if kind == "dynamic":
        cache = DynamicCache(ddp_cache_data=past_key_values, config=model.config)
    else:
        capacity = past_key_values[0][0].shape[2]
        context = attention_mask.shape[1]
        cache = StaticCache(config=model.config, max_cache_len=capacity)
        for layer, (keys, values) in zip(cache.layers, past_key_values, strict=True):
            layer.lazy_initialization(keys, values)
            # StaticCache updates its buffers in place. Clone caller storage
            # and derive the cursor from a bounded shape, never a data value.
            layer.keys = keys.clone()
            layer.values = values.clone()
            layer.cumulative_length = torch.ones_like(input_ids[0]) * (context - 1)
        attention_mask = pad(attention_mask, (0, capacity - context))

    result = model(input_ids=input_ids, attention_mask=attention_mask, past_key_values=cache,
                   use_cache=use_cache, return_dict=True)
    # No mutable Python object or model-specific cache crosses the tensor ABI.
    layers = tuple((layer.keys, layer.values) for layer in result.past_key_values.layers)
    return {"logits": result.logits, "past_key_values": layers}
