"""Reference beats from the original PyTorch Beat This!, for checking the C# port.

Usage: python beat_this_reference.py <audio> <onnx model> <out.json>
Writes reference beat times, the reference log-mel spectrogram stats, and how far the
ONNX export's logits differ from PyTorch's on the same spectrogram.
"""
import json
import sys

import numpy as np
import onnxruntime as ort
import torch
from beat_this.inference import Audio2Frames, File2Beats, load_audio
from beat_this.preprocessing import LogMelSpect

audio_path, onnx_path, out_path = sys.argv[1:4]

f2b = File2Beats(checkpoint_path="final0", device="cpu", dbn=False)
beats, downbeats = f2b(audio_path)

signal, sr = load_audio(audio_path)
if signal.ndim == 2:
    signal = signal.mean(1)
import soxr
signal = soxr.resample(signal, in_rate=sr, out_rate=22050)
spect = LogMelSpect(device="cpu")(torch.tensor(signal, dtype=torch.float32))

window = spect[:1500].unsqueeze(0)
with torch.inference_mode():
    torch_out = f2b.frames2beats  # noqa: keep reference objects alive
    model = f2b.model
    ref_beat = model(window)["beat"].numpy()
sess = ort.InferenceSession(onnx_path, providers=["CPUExecutionProvider"])
onnx_beat = sess.run(["beat"], {"input_spectrogram": window.numpy()})[0]

json.dump({
    "beats": beats.tolist(),
    "downbeats": downbeats.tolist(),
    "spect_frames": int(spect.shape[0]),
    "spect_first_frame_mean": float(spect[:, :].mean()),
    "onnx_vs_torch_max_abs_logit_diff": float(np.abs(ref_beat - onnx_beat).max()),
    "spect_head": spect[:3, :8].numpy().tolist(),
}, open(out_path, "w"), indent=1)
print("reference beats", len(beats), beats[:5], "onnx diff", float(np.abs(ref_beat - onnx_beat).max()))
