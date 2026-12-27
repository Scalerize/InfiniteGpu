"""Approval for one reviewed, test-owned local program, including the UTF-8 BOM."""

import hashlib
from pathlib import Path

CODE = """from torch import nn

class LocalReadout(nn.Module):
    def __init__(self):
        super().__init__()
        self.features = nn.Linear(4, 7)
        self.readout = nn.Linear(7, 3)

    def forward(self, x, labels=None):
        logits = self.readout(self.features(x).tanh())
        if labels is None:
            return {"logits": logits}
        difference = logits - labels
        return {"logits": logits, "loss": (difference * difference).mean()}

def build():
    return LocalReadout()
""".replace("\n", "\r\n").encode("utf-8-sig")
APPROVAL = hashlib.sha256(CODE).hexdigest()


def approval(root: Path) -> str | None:
    path = root / "model.py"
    if not path.exists():
        return None
    if path.is_symlink() or path.stat().st_nlink != 1 or path.read_bytes() != CODE:
        raise ValueError("This is not the reviewed frozen-module test source")
    return APPROVAL
