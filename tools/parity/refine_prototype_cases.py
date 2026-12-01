"""Writes the research prototype's synthetic test songs, plus its own scores, for checking the
C# refinement engine against it.

Usage: python refine_prototype_cases.py <prototype folder> <out folder>
For each condition and seed: song.wav (22.05 kHz), sample_<lane>.wav, truth.json, and the
prototype's onset F (fit + threshold arm, no corrections) in prototype.json.
"""
import json
import sys
from pathlib import Path

import numpy as np
import soundfile as sf

proto, out = Path(sys.argv[1]), Path(sys.argv[2])
sys.path.insert(0, str(proto))
from hsproto import dsp, refine, synth  # noqa: E402

LANES = (("kick", 5), ("clap", 5), ("hat", 3))
scores = {}
for condition in synth.CONDITIONS:
    for seed in (0, 1, 2):
        case = synth.make_case(condition, seed)
        folder = out / f"{condition.replace(' ', '_')}_{seed}"
        folder.mkdir(parents=True, exist_ok=True)
        sf.write(folder / "song.wav", case["audio"].astype(np.float32), dsp.SR, subtype="FLOAT")
        for lane, _ in LANES:
            sf.write(folder / f"sample_{lane}.wav", case["user"][lane].astype(np.float32), dsp.SR, subtype="FLOAT")
        json.dump(case["truth"], open(folder / "truth.json", "w"))

        lanes = [refine.Lane(name, refine.sample_template(case["user"][name]), min_gap=gap) for name, gap in LANES]
        for lane in lanes:
            lane.use_learning = False
        session = refine.Session(dsp.mel_mag(case["audio"]), lanes)
        session.refit()
        f = {name: dsp.f_measure(case["truth"][name], [h["t"] for h in session.hits(name)])[0] for name, _ in LANES}
        scores[folder.name] = f
        print(folder.name, {k: round(v, 3) for k, v in f.items()}, flush=True)
json.dump(scores, open(out / "prototype.json", "w"), indent=1)
