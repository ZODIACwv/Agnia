"""Batched log-mel augmentation on the active PyTorch device."""

import torch


@torch.no_grad()
def distort(clips, lengths, generator=None):
    batch, frames, bands = clips.shape
    device = clips.device
    random = torch.rand(7, batch, 1, device=device, generator=generator)
    speed, gain, tilt, time_size, time_offset, band_size, band_offset = random
    time = torch.arange(frames, device=device)[None, :]
    lengths = lengths[:, None]
    midpoint = (lengths - 1) / 2
    positions = ((time - midpoint) * (0.90 + 0.20 * speed) + midpoint).clamp_min(0)
    positions = torch.minimum(positions, lengths - 1)
    left = positions.long()
    right = torch.minimum(left + 1, lengths - 1)
    first = clips.gather(1, left.unsqueeze(-1).expand_as(clips))
    second = clips.gather(1, right.unsqueeze(-1).expand_as(clips))
    warped = torch.lerp(first, second, (positions - left).unsqueeze(-1))

    # Apply gain and a spectral tilt in mel power.
    frequency = torch.linspace(-1, 1, bands, device=device)
    eq = ((gain - 0.5) * 1.10 + (tilt - 0.5) * frequency).exp()
    warped = (warped.expm1() * eq.unsqueeze(1)).log1p()
    noise = torch.randn(clips.shape, device=device, generator=generator)
    warped = (warped + 0.045 * noise).clamp_min(0)

    width = (time_size * (lengths.div(6, rounding_mode="floor").clamp_max(44) + 1)).long()
    start = (time_offset * (lengths - width + 1)).long()
    time_mask = (time >= lengths) | ((time >= start) & (time < start + width))
    width = (band_size * 7).long()
    start = (band_offset * (bands - width + 1)).long()
    band = torch.arange(bands, device=device)
    band_mask = (band >= start) & (band < start + width)
    return warped.masked_fill(time_mask.unsqueeze(-1) | band_mask.unsqueeze(1), 0)
