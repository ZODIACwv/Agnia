"""Deterministic waveform views using FFmpeg audio filters and codecs."""

from pathlib import Path
import subprocess
import tempfile
import wave

import numpy as np

from features import SAMPLE_RATE

VERSION = "wave-v1"
EFFECTS = ("codec", "tempo", "room")
OUTPUT = ["-ac", "1", "-ar", str(SAMPLE_RATE), "-f", "f32le", "pipe:1"]


def ffmpeg(args, audio=None):
    return subprocess.run(
        ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "1",
         "-filter_threads", "1", "-filter_complex_threads", "1", *args],
        input=audio, capture_output=True, check=True,
    ).stdout


def view_tempo(effect, seed):
    if effect != "tempo":
        return 1.0
    rng = np.random.default_rng(seed)
    return round(float(rng.choice([rng.uniform(0.77, 0.90), rng.uniform(1.12, 1.30)])), 4)


def waveform_view(path, effect, seed):
    rng = np.random.default_rng(seed)
    source = ["-i", str(path)]
    if effect == "codec":
        ratio = rng.uniform(2.2, 6.0)
        encoded = ffmpeg([
            *source, "-map", "0:a:0", "-ac", "1", "-ar", str(SAMPLE_RATE),
            "-af", f"acompressor=threshold=0.10:ratio={ratio:.3f}:attack=10:release=100",
            "-c:a", "libmp3lame", "-b:a", f"{rng.choice([24, 32, 40, 48])}k",
            "-f", "mp3", "pipe:1",
        ])
        return ffmpeg(["-f", "mp3", "-i", "pipe:0", *OUTPUT], encoded)

    if effect == "tempo":
        tempo = view_tempo(effect, seed)
        cutoff = int(rng.integers(4200, 9200))
        return ffmpeg([*source, "-map", "0:a:0", "-af", f"atempo={tempo},lowpass=f={cutoff}", *OUTPUT])

    decay = rng.uniform(0.18, 0.57)
    time = np.arange(int(SAMPLE_RATE * decay)) / SAMPLE_RATE
    tail = rng.standard_normal(len(time)) * np.exp(-6.9 * time / decay)
    tail[:int(SAMPLE_RATE * 0.012)] = 0
    tail *= rng.uniform(0.20, 0.48) / np.linalg.norm(tail)
    tail[0] = 0.75
    noise = rng.uniform(0.003, 0.013)
    color = rng.choice(["white", "pink", "brown"])
    with tempfile.TemporaryDirectory() as directory:
        impulse = Path(directory) / "room.wav"
        with wave.open(str(impulse), "wb") as stream:
            stream.setparams((1, 2, SAMPLE_RATE, 0, "NONE", "not compressed"))
            stream.writeframes((tail * 32767).astype("<i2").tobytes())
        graph = (
            f"[0:a:0]aformat=sample_fmts=fltp:sample_rates={SAMPLE_RATE}:channel_layouts=mono[src];"
            "[src][1:a]afir=dry=1:wet=1:gtype=none:irnorm=-1[room];"
            f"anoisesrc=r={SAMPLE_RATE}:a={noise:.5f}:c={color}:s={seed & 0xFFFFFFFF}[noise];"
            "[room][noise]amix=inputs=2:duration=first:normalize=0[out]"
        )
        return ffmpeg([*source, "-i", str(impulse), "-filter_complex", graph, "-map", "[out]", *OUTPUT])
