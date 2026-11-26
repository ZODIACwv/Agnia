"""The log-mel contract shared with Core/LogMelSpectrogram.cs."""

import numpy as np

SAMPLE_RATE = 22050
FFT_SIZE = 1024
HOP = 512
BINS = 64
CLIP_FRAMES = 512
MAX_CLIPS = 5
FEATURE_VERSION = "logmel-v1"

WINDOW = (0.5 - 0.5 * np.cos(2 * np.pi * np.arange(FFT_SIZE) / FFT_SIZE)).astype(np.float32)


def mel_filters():
    endpoints = 2595 * np.log10(1 + np.array([30.0, 10000.0]) / 700)
    edges = 700 * (10 ** (np.linspace(*endpoints, BINS + 2) / 2595) - 1)
    hz = np.fft.rfftfreq(FFT_SIZE, 1 / SAMPLE_RATE)[:, None]
    rising = (hz - edges[:-2]) / (edges[1:-1] - edges[:-2])
    falling = (edges[2:] - hz) / (edges[2:] - edges[1:-1])
    return np.maximum(0, np.minimum(rising, falling)).astype(np.float32)


FILTERS = mel_filters()


def log_mel(samples):
    if len(samples) == 0:
        raise ValueError("the track contains no decoded audio")
    if len(samples) < FFT_SIZE:
        samples = np.pad(samples, (0, FFT_SIZE - len(samples)))
    frames = np.lib.stride_tricks.sliding_window_view(samples, FFT_SIZE)[::HOP]
    out = np.empty((len(frames), BINS), dtype=np.float32)
    for start in range(0, len(frames), 2048):
        chunk = frames[start:start + 2048]
        power = (np.abs(np.fft.rfft(chunk * WINDOW)) ** 2 / FFT_SIZE).astype(np.float32)
        out[start:start + len(chunk)] = np.log1p(100 * (power @ FILTERS))
    return out


def read_clip(mel, start):
    clip = np.zeros((CLIP_FRAMES, BINS), dtype=np.float32)
    frames = mel[start:start + CLIP_FRAMES]
    clip[:len(frames)] = frames
    return clip


def track_clips(mel):
    last = max(0, len(mel) - CLIP_FRAMES)
    count = min(MAX_CLIPS, last + 1)
    starts = [0] if count == 1 else [last * i // (count - 1) for i in range(count)]
    return np.stack([read_clip(mel, start) for start in starts])
