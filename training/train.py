"""Train the Agnia encoder and save the best validation checkpoint."""

import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import time

import numpy as np
import torch
from torch.nn import functional as F
from torch.utils.data import DataLoader, Dataset

from augment import distort
from features import CLIP_FRAMES, FEATURE_VERSION, read_clip, track_clips
from model import Encoder


def has_negatives(tracks):
    genres = {track["genre"] for track in tracks}
    return len(tracks) >= 2 and ("" in genres or len(genres) > 1)


def split_tracks(tracks, fraction, seed):
    rng = np.random.default_rng(seed)
    groups = defaultdict(list)
    for track in tracks:
        groups[track["genre"]].append(track)

    train, val = [], []
    for group in groups.values():
        rng.shuffle(group)
        count = min(len(group) - 1, max(1, round(len(group) * fraction)))
        val.extend(group[:count])
        train.extend(group[count:])
    if has_negatives(train) and has_negatives(val):
        return train, val

    count = min(len(tracks) - 2, max(2, round(len(tracks) * fraction)))
    for _ in range(256):
        order = rng.permutation(len(tracks))
        val = [tracks[i] for i in order[:count]]
        train = [tracks[i] for i in order[count:]]
        if has_negatives(train) and has_negatives(val):
            return train, val
    raise ValueError("train and validation each need independent tracks from different genres or with unknown genre")


def positive_start(start, last, rng):
    minimum_gap = CLIP_FRAMES // 2
    if max(start, last - start) >= minimum_gap and rng.random() < 0.25:
        directions = [sign for sign, available in [(-1, start), (1, last - start)] if available >= minimum_gap]
        direction = int(rng.choice(directions))
        available = start if direction < 0 else last - start
        distance = int(rng.integers(minimum_gap, min(available, CLIP_FRAMES * 3 // 2) + 1))
        return start + direction * distance
    return max(0, min(last, start + int(rng.integers(-64, 65))))


class TrackPairs(Dataset):
    def __init__(self, root, tracks, seed, validation=False):
        self.root = root
        self.tracks = sorted(tracks, key=lambda track: track["genre"])
        self.seed = seed
        self.validation = validation
        self.genre_ids = {}
        self.bounds = {}
        start = 0
        counts = Counter(track["genre"] for track in self.tracks)
        for genre, count in counts.items():
            self.genre_ids[genre] = len(self.genre_ids) + 1 if genre else 0
            self.bounds[genre] = (start, start + count)
            start += count

    def __len__(self):
        return len(self.tracks)

    def mel(self, index):
        return np.load(self.root / self.tracks[index]["mel"], mmap_mode="r", allow_pickle=False)

    def candidate_clip(self, index, original, start, rng):
        views = self.tracks[index].get("views") or []
        if views and rng.random() < 0.75:
            view = views[int(rng.integers(len(views)))]
            original = np.load(self.root / view["mel"], mmap_mode="r", allow_pickle=False)
            center = (start + CLIP_FRAMES / 2) / view["tempo"]
            start = max(0, min(len(original) - CLIP_FRAMES, round(center - CLIP_FRAMES / 2)))
        return read_clip(original, start), min(len(original), CLIP_FRAMES)

    def __getitem__(self, index):
        seed = self.seed + index if self.validation else np.random.randint(0, 2**32, dtype=np.uint32)
        rng = np.random.default_rng(seed)
        genre = self.tracks[index]["genre"]
        low, high = self.bounds[genre] if genre else (index, index + 1)
        negative = int(rng.integers(len(self) - (high - low)))
        if negative >= low:
            negative += high - low

        mel = self.mel(index)
        last = max(0, len(mel) - CLIP_FRAMES)
        start = last // 2 if self.validation else int(rng.integers(last + 1))
        anchor = read_clip(mel, start)
        positive, positive_length = self.candidate_clip(index, mel, positive_start(start, last, rng), rng)

        other_mel = self.mel(negative)
        other_last = max(0, len(other_mel) - CLIP_FRAMES)
        other_start = other_last // 2 if self.validation else int(rng.integers(other_last + 1))
        other, negative_length = self.candidate_clip(negative, other_mel, other_start, rng)
        return (
            anchor, positive, other, positive_length, negative_length,
            index, negative, self.genre_ids[genre], self.genre_ids[self.tracks[negative]["genre"]],
        )


def contrastive_loss(anchors, candidates, ids, candidate_ids, genres, candidate_genres):
    logits = anchors.float() @ candidates.float().T / 0.1
    targets = torch.arange(len(anchors), device=anchors.device)
    allowed = ids[:, None] != candidate_ids
    allowed &= (genres[:, None] == 0) | (genres[:, None] != candidate_genres)
    # An explicit negative may also occur among the batch positives or negatives.
    same_track = candidate_ids[:, None] == candidate_ids
    positions = torch.arange(len(candidate_ids), device=anchors.device)
    first = ~((positions[:, None] > positions) & same_track).any(dim=1)
    allowed &= first
    allowed[targets, targets] = True
    logits = logits.masked_fill(~allowed, -torch.inf)
    return F.cross_entropy(logits, targets), (logits.argmax(dim=1) == targets).sum()


def run_epoch(model, loader, device, epoch, optimizer=None):
    training = optimizer is not None
    model.train(training)
    generator = None if training else torch.Generator(device=device).manual_seed(loader.dataset.seed)
    loss_total = correct = count = 0
    for batch_number, batch in enumerate(loader, 1):
        anchor, positive, other, lengths, negative_lengths, ids, negative_ids, genres, negative_genres = (
            item.to(device, non_blocking=True) for item in batch
        )
        augmented = distort(torch.cat((positive, other)), torch.cat((lengths, negative_lengths)), generator)
        with torch.set_grad_enabled(training):
            if training:
                optimizer.zero_grad(set_to_none=True)
            embeddings = model(torch.cat((anchor, augmented)))
            anchors, candidates = embeddings[:len(ids)], embeddings[len(ids):]
            loss, hits = contrastive_loss(
                anchors, candidates, ids, torch.cat((ids, negative_ids)),
                genres, torch.cat((genres, negative_genres)),
            )
            batch_loss = loss.detach().item()
            if not np.isfinite(batch_loss):
                phase = "train" if training else "validation"
                raise RuntimeError(f"Non-finite {phase} loss at epoch {epoch}, batch {batch_number}: {batch_loss}")
            if training:
                loss.backward()
                optimizer.step()
        loss_total += batch_loss * len(ids)
        correct += hits
        count += len(ids)
    return loss_total / count, correct.item() / count


@torch.inference_mode()
def genre_retrieval(model, validation, device):
    labeled = [(i, validation.genre_ids[track["genre"]])
               for i, track in enumerate(validation.tracks) if track["genre"]]
    counts = Counter(genre for _, genre in labeled)
    if not any(count > 1 for count in counts.values()):
        print("Validation genre top-1 unavailable: no labeled genre has multiple held-out tracks.")
        return

    model.eval()
    embeddings = []
    for index, _ in labeled:
        inputs = torch.from_numpy(track_clips(validation.mel(index))).to(device)
        embeddings.append(F.normalize(model(inputs).mean(dim=0), dim=0).cpu())
    matrix = torch.stack(embeddings)
    labels = torch.tensor([genre for _, genre in labeled])
    eligible = torch.tensor([counts[genre] > 1 for _, genre in labeled])
    hits = 0
    for queries in torch.arange(len(matrix))[eligible].split(256):
        scores = matrix[queries] @ matrix.T
        scores[torch.arange(len(queries)), queries] = -torch.inf
        hits += (labels[scores.argmax(dim=1)] == labels[queries]).sum().item()
    count = eligible.sum().item()
    print(f"Best checkpoint validation genre top-1: {hits / count:.1%} ({count} queries)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, default=Path(__file__).parent / "cache")
    parser.add_argument("--run", type=Path, default=Path(__file__).parent / "runs" / "default")
    parser.add_argument("--epochs", type=int, default=40)
    parser.add_argument("--patience", type=int, default=8)
    parser.add_argument("--batch-size", type=int, default=16)
    parser.add_argument("--workers", type=int, default=0)
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--val-fraction", type=float, default=0.15)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--device", choices=("auto", "cpu", "cuda"), default="auto")
    args = parser.parse_args()
    if min(args.epochs, args.patience, args.batch_size, args.threads) < 1 or args.workers < 0:
        parser.error("epochs, patience, batch size and threads must be positive; workers must be nonnegative")
    if not 0 < args.val_fraction < 0.5 or not 0 <= args.seed < 2**32:
        parser.error("val fraction must be between 0 and 0.5 and seed must be a uint32")

    manifest = json.loads((args.cache / "manifest.json").read_text(encoding="utf-8"))
    if manifest["features"] != FEATURE_VERSION:
        parser.error("feature cache version differs; run prepare.py again")
    if not any(track.get("views") for track in manifest["tracks"]):
        print("No cached waveform views. Run prepare.py to add codec, tempo and room effects.", flush=True)
    try:
        training, validation = split_tracks(manifest["tracks"], args.val_fraction, args.seed)
    except ValueError as exc:
        parser.error(str(exc))

    torch.manual_seed(args.seed)
    np.random.seed(args.seed)
    torch.set_num_threads(args.threads)
    cuda = torch.cuda.is_available()
    if args.device == "cuda" and not cuda:
        parser.error("CUDA is unavailable in the installed PyTorch build")
    device = torch.device(("cuda" if cuda else "cpu") if args.device == "auto" else args.device)
    train_set = TrackPairs(args.cache, training, args.seed)
    val_set = TrackPairs(args.cache, validation, args.seed, validation=True)
    options = dict(batch_size=args.batch_size, num_workers=args.workers,
                   persistent_workers=args.workers > 0, pin_memory=device.type == "cuda")
    train_loader = DataLoader(train_set, shuffle=True, **options)
    val_loader = DataLoader(val_set, **options)
    model = Encoder().to(device)
    optimizer = torch.optim.AdamW(model.parameters(), lr=3e-4, weight_decay=1e-3)
    schedule = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=args.epochs, eta_min=2e-5)
    args.run.mkdir(parents=True, exist_ok=True)
    checkpoint = args.run / "best.pt"
    split = dict(train=[track["path"] for track in training], validation=[track["path"] for track in validation])
    (args.run / "split.json").write_text(json.dumps(split, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"{device} (FP32): {len(train_set)} train tracks, {len(val_set)} validation tracks", flush=True)
    best = float("inf")
    stale = 0
    for epoch in range(1, args.epochs + 1):
        start = time.perf_counter()
        train_loss, _ = run_epoch(model, train_loader, device, epoch, optimizer)
        val_loss, val_top1 = run_epoch(model, val_loader, device, epoch)
        schedule.step()
        print(f"Epoch {epoch:03d}: train={train_loss:.4f} val={val_loss:.4f} "
              f"pair top-1={val_top1:.1%} ({time.perf_counter() - start:.1f}s)", flush=True)
        if val_loss < best - 1e-4:
            best, stale = val_loss, 0
            temporary = checkpoint.with_suffix(".tmp")
            torch.save(dict(model=model.state_dict(), features=FEATURE_VERSION, epoch=epoch, val_loss=val_loss), temporary)
            temporary.replace(checkpoint)
        else:
            stale += 1
            if stale >= args.patience:
                break
    state = torch.load(checkpoint, map_location=device, weights_only=True)
    model.load_state_dict(state["model"])
    genre_retrieval(model, val_set, device)
    print(f"Best checkpoint (epoch {state['epoch']}): {checkpoint}")


if __name__ == "__main__":
    main()
