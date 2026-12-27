"""One ABI per process for the separately versioned CPU training runtime."""

from __future__ import annotations

import sys
from pathlib import Path

from .contract import is_link, require


def training_runtime():
    # The inference and training wheels share an import name. Refuse an
    # already-loaded inference runtime instead of rebinding Python modules.
    sidecar = Path(sys.prefix).resolve() / "training-cpu"
    require(sidecar.is_dir() and not is_link(sidecar), "missing_dependency")
    if str(sidecar) not in sys.path:
        sys.path.insert(0, str(sidecar))
    import onnxruntime as rt
    require(Path(rt.__file__).resolve().is_relative_to(sidecar) and rt.__version__ == "1.19.2",
            "missing_dependency")
    rt.disable_telemetry_events()
    return rt


def session_options(runtime):
    options = runtime.SessionOptions()
    options.intra_op_num_threads = options.inter_op_num_threads = 1
    options.log_severity_level = 4
    return options
