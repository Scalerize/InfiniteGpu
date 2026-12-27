"""Write the same bounded synthetic GGUF layout for video denoisers."""

import struct
import torch


def save_gguf(path, parameters, flatten=False, invalid=False):
    """Write a small GGUF v3 with dense 5D filters and Q4_K linear weights.

    All eight scale and minimum groups are set to one. The inverse path used
    by the reference is plain PyTorch arithmetic and never decodes the GGUF.
    """
    def string(value):
        blob = value.encode("ascii")
        return struct.pack("<Q", len(blob)) + blob

    def q4k(weight):
        blocks = weight.view(-1, 256)
        d = (blocks.abs().amax(dim=1, keepdim=True) / 7).half()
        levels = (blocks / d.float()).round().clamp(-8, 7)
        weight.copy_((levels * d.float()).view_as(weight))
        lanes = (levels + 8).byte().reshape(-1, 4, 2, 32)
        nibbles = (lanes[:, :, 0] | lanes[:, :, 1] << 4).flatten(1)
        constants = torch.tensor([1] * 8 + [17] * 4, dtype=torch.uint8).expand(len(d), -1)
        scales = torch.cat((d, 8 * d), 1).view(torch.uint8)
        return torch.cat((scales, constants, nibbles), 1).numpy().tobytes()

    def packed(name, value):
        return name.startswith("blocks.") and value.ndim == 2 and value.shape[1] % 256 == 0

    shapes = {k: v.shape for k, v in parameters.items() if flatten and v.ndim > 1 and not packed(k, v)}
    header = bytearray(struct.pack("<4sIQQ", b"GGUF", 3, len(parameters), 3 + len(shapes)))
    header += string("general.architecture") + struct.pack("<I", 8) + string("wan")
    header += string("general.quantization_version") + struct.pack("<II", 4, 2)
    header += string("general.file_type") + struct.pack("<II", 4, 15)
    for key, shape in shapes.items():
        header += string("comfy.gguf.orig_shape." + key) + struct.pack("<IIQ", 9, 5, len(shape))
        if invalid and key == "adaln_t_table":
            shape = (shape[0] + 1, shape[1])
        header += struct.pack("<" + "i" * len(shape), *shape)
    data = bytearray()
    for name, value in parameters.items():
        quantized = packed(name, value)
        if name in shapes:
            value = value.flatten()
        data.extend(bytes(-len(data) % 32))
        header += string(name) + struct.pack("<I", value.ndim)
        header += struct.pack("<" + "Q" * value.ndim, *reversed(value.shape))
        header += struct.pack("<IQ", 12 if quantized else 0, len(data))
        data.extend(q4k(value) if quantized else value.numpy().astype("<f4").tobytes())
    header.extend(bytes(-len(header) % 32))
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(header + data)
