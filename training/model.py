import torch
from torch import nn
from torch.nn import functional as F

EMBEDDING_SIZE = 32


class ResidualBlock(nn.Module):
    def __init__(self, channels_in, channels_out):
        super().__init__()
        self.main = nn.Sequential(
            nn.Conv2d(channels_in, channels_out, 3, stride=2, padding=1, bias=False),
            nn.BatchNorm2d(channels_out),
            nn.SiLU(),
            nn.Conv2d(channels_out, channels_out, 3, padding=1, bias=False),
            nn.BatchNorm2d(channels_out),
        )
        self.skip = nn.Sequential(
            nn.Conv2d(channels_in, channels_out, 1, stride=2, bias=False),
            nn.BatchNorm2d(channels_out),
        )

    def forward(self, x):
        return F.silu(self.main(x) + self.skip(x))


class Encoder(nn.Module):
    def __init__(self):
        super().__init__()
        self.features = nn.Sequential(
            nn.Conv2d(1, 24, 5, stride=2, padding=2, bias=False),
            nn.BatchNorm2d(24),
            nn.SiLU(),
            ResidualBlock(24, 48),
            ResidualBlock(48, 96),
            ResidualBlock(96, 128),
        )
        self.embedding = nn.Sequential(
            nn.Linear(128 * 4 * 2, 256),
            nn.LayerNorm(256),
            nn.SiLU(),
            nn.Linear(256, EMBEDDING_SIZE),
        )

    def forward(self, log_mel):
        x = self.features(log_mel.unsqueeze(1))
        mean = x.mean(dim=2)
        centered = x - mean.unsqueeze(2)
        std = (centered.square().mean(dim=2) + 1e-5).sqrt()
        x = torch.cat((mean, std), dim=1).flatten(1)
        return F.normalize(self.embedding(x), dim=1)
