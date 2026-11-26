"""Decode a recursive MP3 collection and cache log-mel features."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import csv
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

import numpy as np

from features import FEATURE_VERSION, SAMPLE_RATE, log_mel
from wave_views import EFFECTS, VERSION as WAVE_VERSION, view_tempo, waveform_view


def normalize_genre(value):
    genre = " ".join((value or "").casefold().split())
    return "" if genre in {"unknown", "none", "unspecified", "n/a", "не указан"} else genre


def read_genres(path):
    if path is None:
        return {}
    with path.open(encoding="utf-8-sig", newline="") as stream:
        reader = csv.DictReader(stream)
        if not {"path", "genre"}.issubset(reader.fieldnames or []):
            raise ValueError("genre CSV must have path and genre columns")
        return {
            Path(row["path"]).as_posix().casefold(): normalize_genre(row["genre"])
            for row in reader
        }


def probe_genre(path):
    probe = subprocess.run(
        ["ffprobe", "-v", "error", "-show_entries", "format_tags=genre:stream_tags=genre",
         "-of", "json", str(path)], capture_output=True, check=True,
    )
    metadata = json.loads(probe.stdout)
    for entry in [metadata.get("format", {}), *metadata.get("streams", [])]:
        for name, value in entry.get("tags", {}).items():
            if name.casefold() == "genre" and normalize_genre(value):
                return normalize_genre(value)
    return ""


def save_mel(target, pcm, dtype=np.float32):
    mel = log_mel(np.frombuffer(pcm, dtype="<f4"))
    if not np.isfinite(mel).all():
        raise ValueError("non-finite log-mel values")
    with tempfile.NamedTemporaryFile(dir=target.parent, suffix=".npy", delete=False) as stream:
        temp = Path(stream.name)
    try:
        np.save(temp, mel.astype(dtype, copy=False))
        temp.replace(target)
    finally:
        temp.unlink(missing_ok=True)


def cache_track(path, relative_path, genres, cache, wave_views):
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    target = cache / f"{FEATURE_VERSION}-{digest}.npy"
    if not target.exists():
        decode = subprocess.run(
            ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "1", "-i", str(path),
             "-map", "0:a:0", "-ac", "1", "-ar", str(SAMPLE_RATE), "-f", "f32le", "pipe:1"],
            capture_output=True, check=True,
        )
        save_mel(target, decode.stdout)

    views = []
    for i, effect in enumerate(EFFECTS) if wave_views else ():
        seed = int(digest[:16], 16) + i
        tempo = view_tempo(effect, seed)
        view = cache / f"{FEATURE_VERSION}-{WAVE_VERSION}-{digest}-{effect}.npy"
        try:
            if not view.exists():
                save_mel(view, waveform_view(path, effect, seed), dtype=np.float16)
            views.append(dict(mel=view.name, tempo=tempo))
        except (subprocess.CalledProcessError, OSError, ValueError) as exc:
            reason = exc.stderr.decode(errors="replace").strip() if isinstance(exc, subprocess.CalledProcessError) else exc
            print(f"Skipping {effect} view for {path}: {reason}", file=sys.stderr)

    key = relative_path.casefold()
    genre = genres[key] if key in genres else probe_genre(path)
    return dict(path=relative_path, genre=genre, mel=target.name, views=views)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("music", type=Path)
    parser.add_argument("--genres", type=Path, help="CSV with path,genre, relative to music root")
    parser.add_argument("--cache", type=Path, default=Path(__file__).parent / "cache")
    parser.add_argument("--workers", type=int, default=4)
    parser.add_argument("--no-wave-views", action="store_true", help="cache only the clean log-mel features")
    args = parser.parse_args()
    if not args.music.is_dir() or args.workers < 1:
        parser.error("music must be a directory and workers must be positive")
    if any(shutil.which(tool) is None for tool in ("ffmpeg", "ffprobe")):
        parser.error("ffmpeg and ffprobe must be on PATH")

    music = args.music.resolve()
    paths = sorted(path for path in music.rglob("*") if path.suffix.lower() == ".mp3" and path.is_file())
    if not paths:
        parser.error("no MP3 files found")
    genres = read_genres(args.genres)
    cache = args.cache.resolve()
    cache.mkdir(parents=True, exist_ok=True)

    def prepare(path):
        try:
            return cache_track(path, path.relative_to(music).as_posix(), genres, cache, not args.no_wave_views)
        except subprocess.CalledProcessError as exc:
            print(f"Skipping {path}: {exc.stderr.decode(errors='replace').strip()}", file=sys.stderr)
        except (OSError, ValueError) as exc:
            print(f"Skipping {path}: {exc}", file=sys.stderr)
        return None

    unique = {}
    with ThreadPoolExecutor(max_workers=args.workers) as pool:
        for index, track in enumerate(pool.map(prepare, paths), 1):
            if track is not None:
                previous = unique.get(track["mel"])
                if previous is None or (not previous["genre"] and track["genre"]):
                    unique[track["mel"]] = track
            if index % 100 == 0:
                print(f"Prepared {index}/{len(paths)} files", flush=True)
    if not unique:
        parser.error("no MP3 files could be decoded")
    manifest = cache / "manifest.json"
    with tempfile.NamedTemporaryFile(dir=cache, mode="w", encoding="utf-8", delete=False) as stream:
        json.dump(dict(features=FEATURE_VERSION, tracks=list(unique.values())), stream, ensure_ascii=False, indent=2)
        temporary = Path(stream.name)
    temporary.replace(manifest)
    known = sum(bool(track["genre"]) for track in unique.values())
    views = sum(len(track["views"]) for track in unique.values())
    print(f"{len(unique)} distinct tracks ({known} labeled), {views} waveform views, manifest: {manifest}")


if __name__ == "__main__":
    main()
