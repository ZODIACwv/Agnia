"""Export a trained checkpoint as contrastive.onnx and verify ONNX Runtime parity."""

import argparse
from pathlib import Path
import tempfile

import numpy as np
import onnx
import onnxruntime as ort
import torch

from features import BINS, CLIP_FRAMES, FEATURE_VERSION
from model import EMBEDDING_SIZE, Encoder


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkpoint", type=Path)
    parser.add_argument("--output", type=Path, default=Path(__file__).parent.parent / "contrastive.onnx")
    args = parser.parse_args()
    torch.set_num_threads(4)
    state = torch.load(args.checkpoint, map_location="cpu", weights_only=True)
    if state["features"] != FEATURE_VERSION:
        parser.error("checkpoint feature version differs from the app")
    model = Encoder().eval()
    model.load_state_dict(state["model"])
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=args.output.parent, suffix=".onnx", delete=False) as stream:
        temporary = Path(stream.name)
    try:
        generator = torch.Generator().manual_seed(42)
        example = torch.rand(1, CLIP_FRAMES, BINS, generator=generator) * 4
        torch.onnx.export(
            model, (example,), str(temporary), input_names=["log_mel"], output_names=["embedding"],
            opset_version=17, dynamo=False,
            dynamic_axes={"log_mel": {0: "clips"}, "embedding": {0: "clips"}},
        )
        onnx.checker.check_model(str(temporary))
        options = ort.SessionOptions()
        options.intra_op_num_threads = 4
        session = ort.InferenceSession(temporary.read_bytes(), options, providers=["CPUExecutionProvider"])
        for count in (1, 5):
            probe = torch.rand(count, CLIP_FRAMES, BINS, generator=generator) * 4
            with torch.inference_mode():
                expected = model(probe).numpy()
            actual, = session.run(["embedding"], {"log_mel": probe.numpy()})
            if actual.shape != (count, EMBEDDING_SIZE) or not np.isfinite(actual).all():
                raise ValueError("ONNX returned a wrong shape or non-finite output")
            np.testing.assert_allclose(actual, expected, atol=2e-5, rtol=1e-4)
            np.testing.assert_allclose(np.linalg.norm(actual, axis=1), 1, atol=1e-5)
        temporary.replace(args.output)
    finally:
        temporary.unlink(missing_ok=True)
    print(f"Verified ONNX: {args.output.resolve()}")


if __name__ == "__main__":
    main()
