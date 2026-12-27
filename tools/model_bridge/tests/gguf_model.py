"""Two projections with a saturating nonlinearity and dynamic batch."""

from torch import nn


class Projection(nn.Module):
    def __init__(self):
        super().__init__()
        self.dense = nn.Linear(256, 256)
        self.output = nn.Linear(256, 16)

    def forward(self, x):
        return self.output(self.dense(x).tanh())


def build():
    return Projection()
