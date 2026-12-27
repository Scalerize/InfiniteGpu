"""Independent projections sharing one image input."""

import torch
from torch import nn


class SpatialProjection(nn.Module):
    def __init__(self):
        super().__init__()
        self.dense = nn.Linear(3, 5)
        self.conv = nn.Conv2d(3, 5, kernel_size=(2, 4), bias=False)
        self.conv.register_buffer("running_mean", torch.zeros(5))

    def forward(self, x):
        features = self.conv(x).mean(dim=(2, 3)) - self.conv.running_mean
        return self.dense(x.mean(dim=(2, 3))) + features.tanh()


def build():
    return SpatialProjection()
