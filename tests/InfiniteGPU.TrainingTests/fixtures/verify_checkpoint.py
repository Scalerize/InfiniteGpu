"""Independent check of the C# worker's saved parameters using the Python ORT runtime."""
import argparse
from pathlib import Path

import numpy as np
from onnxruntime.training.api import CheckpointState


def parameters(path: Path) -> np.ndarray:
    state = CheckpointState.load_checkpoint(path)
    return np.array([state.parameters[name].data.item() for name in ("weight", "bias")])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("folder", type=Path)
    folder = parser.parse_args().folder
    single = parameters(folder / "single.ckpt")
    expected = np.array([2 * (1 - 0.2**3), 0.5 * (1 - 0.8**3)])
    np.testing.assert_allclose(single, expected, rtol=0, atol=1e-6)
    for workers in (2, 3, 4):
        name = "distributed.ckpt" if workers == 2 else f"distributed-{workers}.ckpt"
        distributed = parameters(folder / name)
        np.testing.assert_allclose(distributed, expected, rtol=0, atol=1e-6)
        print("PASS single", single, "workers", workers, distributed, "max absolute difference", abs(single - distributed).max())
    single = parameters(folder / "mini-single.ckpt")
    sync = parameters(folder / "mini-sync.ckpt")
    x = np.arange(-3, 4, dtype=np.float64)
    y = 2 * x + 0.5
    expected = np.zeros(2)
    for _ in range(2):
        for start in range(0, x.size, 3):
            batch = x[start : start + 3]
            residual = expected[0] * batch + expected[1] - y[start : start + 3]
            expected -= 0.2 * np.array([np.mean(residual * batch), residual.mean()])
    np.testing.assert_allclose(single, expected, rtol=0, atol=1e-6)
    np.testing.assert_allclose(sync, expected, rtol=0, atol=1e-6)
    print("PASS strict mini-batch SGD", single, "synchronous", sync, "max absolute difference", abs(single - sync).max())
