"""Export the aufr33/jarredou MDX23C 6-stem DrumSep checkpoint to ONNX.

The graph is the network only (spectrogram in, per-stem spectrograms out); the STFT and
inverse STFT run in the C# host, as for the other spectrogram models. Parity is checked
end to end against mdxnet-infer's own TFC_TDF_net.forward on one real segment.

Usage: python export_drumsep_mdx23c.py <model.ckpt> <model.yaml> <drum stem or mix audio> <out.onnx>
"""
import json
import sys

import numpy as np
import onnx
import onnxruntime as ort
import soundfile as sf
import torch
from mdxnet_infer.config import MDX23CConfig
from mdxnet_infer.inference import MDX23CInference

ckpt, yaml_path, audio_path, out_path = sys.argv[1:5]
engine = MDX23CInference(model_path=ckpt, config_path=yaml_path, device="cpu")
net = engine.model.eval()
cfg = engine.config
segment = cfg.audio.hop_length * (cfg.inference.dim_t - 1)
stems = list(cfg.training.instruments)


class Core(torch.nn.Module):
    """TFC_TDF_net.forward between the STFT and the inverse STFT."""

    def __init__(self, inner):
        super().__init__()
        self.m = inner

    def forward(self, spec):
        m = self.m
        mix = x = m.cac2cws(spec)
        first = x = m.first_conv(x)
        x = x.transpose(-1, -2)
        skips = []
        for block in m.encoder_blocks:
            x = block.tfc_tdf(x)
            skips.append(x)
            x = block.downscale(x)
        x = m.bottleneck_block(x)
        for block in m.decoder_blocks:
            x = block.upscale(x)
            x = torch.cat([x, skips.pop()], 1)
            x = block.tfc_tdf(x)
        x = x.transpose(-1, -2)
        x = x * first
        x = m.final_conv(torch.cat([mix, x], 1))
        x = m.cws2cac(x)
        b, c, f, t = x.shape
        return x.reshape(b, m.num_target_instruments, -1, f, t)


core = Core(net).eval()
audio, sr = sf.read(audio_path, dtype="float32", always_2d=True)
assert sr == cfg.audio.sample_rate, sr
start = min(len(audio) - segment, 60 * sr)
seg = torch.tensor(audio[start:start + segment].T[None])           # [1, 2, L]
spec = net.stft(seg)                                                # [1, 4, dim_f, T]

torch.onnx.export(core, (spec,), out_path, input_names=["spec"], output_names=["out_spec"],
                  opset_version=17, dynamo=False)

model = onnx.load(out_path)
meta = {
    "model_family": "mdx23c",
    "sources": json.dumps(stems),
    "sample_rate": str(cfg.audio.sample_rate),
    "audio_channels": str(cfg.audio.num_channels),
    "segment_samples": str(segment),
    "stft_n_fft": str(cfg.audio.n_fft),
    "stft_hop_length": str(cfg.audio.hop_length),
    "dim_f": str(cfg.audio.dim_f),
    "license": "Not stated by the authors (aufr33, jarredou); treat as non-commercial",
}
for k, v in meta.items():
    model.metadata_props.add(key=k, value=v)
onnx.save(model, out_path)

with torch.inference_mode():
    reference = net(seg).numpy()                                    # full forward incl. STFT
    out_spec = torch.tensor(ort.InferenceSession(out_path, providers=["CPUExecutionProvider"])
                            .run(None, {"spec": spec.numpy()})[0])
    rebuilt = net.stft.inverse(out_spec).numpy()
diff = np.abs(reference - rebuilt).max()
print(f"segment {segment} samples, stems {stems}, end-to-end max |diff| = {diff:.2e} (peak {np.abs(reference).max():.3f})")
assert diff < 1e-3
print("ok", out_path)
