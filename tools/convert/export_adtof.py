"""Export ADTOF Frame_RNN (via xavriley/ADTOF-pytorch) to ONNX, front end included.

Graph input is the plain STFT magnitude [1, T, 1024] (numpy.hanning window of 2048, hop 441,
centred with zero padding, Nyquist bin dropped); the log-spaced filterbank and log10(1 + x)
are inside the graph. Output is per-frame probabilities [1, T, 5] for the classes
kick, snare, tom, hi-hat, cymbal at 100 frames per second.

Usage: python export_adtof.py <drum audio for the parity check> <out.onnx>
"""
import json
import sys

import numpy as np
import onnx
import onnxruntime as ort
import torch
from adtof_pytorch import create_frame_rnn_model, get_default_weights_path, load_pytorch_weights
from adtof_pytorch.audio import create_adtof_processor
from adtof_pytorch.post_processing import FRAME_RNN_THRESHOLDS, LABELS_5

audio_path, out_path = sys.argv[1:3]
processor = create_adtof_processor()
model = load_pytorch_weights(create_frame_rnn_model(processor.get_n_bins()), get_default_weights_path(), strict=True).eval()


class WithFrontEnd(torch.nn.Module):
    def __init__(self, net, filterbank):
        super().__init__()
        self.net = net
        self.register_buffer("filterbank", torch.tensor(filterbank.T.copy()))   # [1024, n_bins]

    def forward(self, magnitude):                                               # [1, T, 1024]
        bands = torch.log10(1.0 + magnitude @ self.filterbank)                  # [1, T, n_bins]
        return self.net(bands.unsqueeze(-1))                                     # [1, T, 5]


wrapped = WithFrontEnd(model, processor.filterbank).eval()
audio = processor.load_audio(audio_path)[: 44100 * 60]
magnitude = torch.tensor(processor.compute_stft(audio).T[None])                 # [1, T, 1024]

torch.onnx.export(wrapped, (magnitude,), out_path, input_names=["magnitude"], output_names=["activations"],
                  dynamic_axes={"magnitude": {1: "time"}, "activations": {1: "time"}}, opset_version=17, dynamo=False)

m = onnx.load(out_path)
for k, v in {
    "model_family": "adtof_frame_rnn",
    "sample_rate": "44100", "fps": "100", "n_fft": "2048", "hop_length": "441",
    "window": "numpy_hanning_symmetric", "pad": "constant", "drop_nyquist_bin": "true",
    "classes": json.dumps(["kick", "snare", "tom", "hihat", "cymbal"]),
    "gm_notes": json.dumps(LABELS_5),
    "thresholds": json.dumps(FRAME_RNN_THRESHOLDS),
    "license": "CC BY-NC-SA 4.0 (ADTOF weights)",
}.items():
    m.metadata_props.add(key=k, value=v)
onnx.save(m, out_path)

with torch.inference_mode():
    reference = model(torch.tensor(processor.apply_filterbank(processor.compute_stft(audio)).T[None, :, :, None])).numpy()
got = ort.InferenceSession(out_path, providers=["CPUExecutionProvider"]).run(None, {"magnitude": magnitude.numpy()})[0]
diff = float(np.abs(reference - got).max())
print(f"frames {got.shape[1]}, max |prob diff| = {diff:.2e}, mean activation per class {got.mean(axis=(0, 1)).round(3)}")
assert diff < 1e-4
print("ok", out_path)
