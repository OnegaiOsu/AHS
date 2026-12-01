"""Compare two pipeline output folders song by song (e.g. two transcribers).

There is no hand-labelled ground truth yet, so this reports proxies, not accuracy:
  - hits per lane group in each run,
  - agreement: share of run A's hits that run B also has (same group, within 30 ms), and back,
  - grid tightness: share of hits within 6 % of a beat from a sixteenth, before snapping,
  - review flags.

Usage: python compare_runs.py <out dir A> <out dir B> [label A] [label B]
       (two run folders holding song folders, or two song folders directly)
"""
import json
import sys
from pathlib import Path

import numpy as np

GROUPS = {"Kick": "kick", "Snare": "snare", "Clap": "snare", "LowTom": "toms", "MidTom": "toms", "HighTom": "toms",
          "ClosedHat": "hihat", "OpenHat": "hihat", "Crash": "cymbal", "Ride": "cymbal"}
ORDER = ["kick", "snare", "toms", "hihat", "cymbal"]


def load(folder):
    hits = json.load(open(folder / "hits.json"))
    grid_file = folder / "grid.json"
    beats = np.array(json.load(open(grid_file))["beatTimes"]) if grid_file.exists() else None
    return hits, beats


def beat_position(beats, t):
    i = int(np.clip(np.searchsorted(beats, t) - 1, 0, len(beats) - 2))
    return i + (t - beats[i]) / (beats[i + 1] - beats[i])


def estimate_offset(hits_a, hits_b):
    """Time shift that best lines up run B's kicks with run A's (different files of one song
    can start at slightly different points). Returns seconds to add to A's times."""
    ka = np.array([h["time"] for h in hits_a if h["lane"] == "Kick"])
    kb = np.array(sorted(h["time"] for h in hits_b if h["lane"] == "Kick"))
    if len(ka) < 8 or len(kb) < 8:
        return 0.0
    candidates = np.arange(-5.0, 5.0, 0.001)
    sample = ka[:: max(1, len(ka) // 100)]
    scores = [np.mean(np.abs(kb[np.clip(np.searchsorted(kb, sample + o), 1, len(kb) - 1) - 1] - (sample + o)) < 0.01)
              + np.mean(np.abs(kb[np.clip(np.searchsorted(kb, sample + o), 0, len(kb) - 1)] - (sample + o)) < 0.01)
              for o in candidates]
    return float(candidates[int(np.argmax(scores))])


def agreement(a, b):
    if not a:
        return float("nan")
    b = np.array(sorted(b)) if b else np.array([1e9])
    return float(np.mean([np.abs(b - t).min() <= 0.030 for t in a]))


root_a, root_b = Path(sys.argv[1]), Path(sys.argv[2])
label_a = sys.argv[3] if len(sys.argv) > 3 else root_a.name
label_b = sys.argv[4] if len(sys.argv) > 4 else root_b.name
if (root_a / "hits.json").exists() and (root_b / "hits.json").exists():
    pairs = [(root_a, root_b)]          # two song folders given directly
else:
    pairs = [(root_a / p.name, root_b / p.name) for p in sorted(root_a.iterdir())
             if (p / "hits.json").exists() and (root_b / p.name / "hits.json").exists()]
for folder_a, folder_b in pairs:
    song = folder_a.name
    hits_a, beats = load(folder_a)
    hits_b, beats_b = load(folder_b)
    beats = beats if beats is not None else beats_b
    beats_b = beats_b if beats_b is not None else beats
    offset = estimate_offset(hits_a, hits_b)
    for h in hits_a:
        h["time"] += offset
    note = (f"  ({label_b} hits come {abs(offset) * 1000:.0f} ms {'earlier' if offset < 0 else 'later'} than {label_a}'s:"
            " the files start at different points, so the runs were lined up first)") if abs(offset) > 0.0005 else ""
    print(f"\n{song}{note}")
    print(f"  {'group':8} {label_a:>10} {label_b:>10}  {label_a}-in-{label_b:<8} {label_b}-in-{label_a:<8} on-16th {label_a}/{label_b}")
    for group in ORDER:
        ta = [h["time"] for h in hits_a if GROUPS[h["lane"]] == group]
        tb = [h["time"] for h in hits_b if GROUPS[h["lane"]] == group]

        def tight(ts, grid, shift=0.0):
            if not ts:
                return float("nan")
            frac = np.array([(beat_position(grid, t - shift) * 4) % 1 for t in ts])
            return float(np.mean(np.minimum(frac, 1 - frac) / 4 < 0.06))

        print(f"  {group:8} {len(ta):10d} {len(tb):10d}  {agreement(ta, tb):16.0%} {agreement(tb, ta):16.0%}   "
              f"{tight(ta, beats, offset):.0%}/{tight(tb, beats_b):.0%}")
    flags_b = {}
    for h in hits_b:
        if h.get("Flag"):
            flags_b[h["Flag"]] = flags_b.get(h["Flag"], 0) + 1
    print(f"  flags in {label_b}: {flags_b}")
