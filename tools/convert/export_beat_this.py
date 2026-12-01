"""Export the Beat This! final0 checkpoint to ONNX (network only, dynamic time axis) and
check it against PyTorch on real log-mel input.

Usage: python export_beat_this.py <audio for the parity check> <out.onnx>
"""
import sys

import numpy as np
import onnxruntime as ort
import soxr
import torch
from beat_this.inference import load_audio, load_model
from beat_this.preprocessing import LogMelSpect

audio_path, out_path = sys.argv[1:3]
model = load_model("final0", device="cpu").eval()


class Wrapper(torch.nn.Module):
    def __init__(self, inner):
        super().__init__()
        self.inner = inner

    def forward(self, spect):
        out = self.inner(spect)
        return out["beat"], out["downbeat"]


wrapper = Wrapper(model).eval()
example = torch.randn(1, 1500, 128)
torch.onnx.export(
    wrapper, (example,), out_path,
    input_names=["spect"], output_names=["beat", "downbeat"],
    dynamic_axes={"spect": {1: "time"}, "beat": {1: "time"}, "downbeat": {1: "time"}},
    opset_version=17, dynamo=False)

signal, sr = load_audio(audio_path)
if signal.ndim == 2:
    signal = signal.mean(1)
signal = soxr.resample(signal, in_rate=sr, out_rate=22050)
spect = LogMelSpect(device="cpu")(torch.tensor(signal, dtype=torch.float32))

sess = ort.InferenceSession(out_path, providers=["CPUExecutionProvider"])
for length in (1500, 700):
    window = spect[:length].unsqueeze(0)
    with torch.inference_mode():
        ref = wrapper(window)
    got = sess.run(None, {"spect": window.numpy()})
    diff = max(float(np.abs(r.numpy() - g).max()) for r, g in zip(ref, got))
    print(f"frames {length}: max |logit diff| = {diff:.2e}")
    assert diff < 1e-3, "export does not match PyTorch"
print("ok", out_path)
