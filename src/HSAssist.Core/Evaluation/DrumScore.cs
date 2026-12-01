using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace HSAssist.Core.Evaluation;

/// <summary>Drum groups scored separately (lanes that are easily confused are grouped, as in ADT papers).</summary>
public enum DrumGroup { Kick, SnareClap, Toms, HiHat, Cymbal }

public sealed record GroupScore(DrumGroup Group, int Truth, int Estimated, int Matched, double Precision, double Recall, double FMeasure);

/// <summary>
/// Scores transcribed hits against hand-corrected ones. The reference is a MIDI file the user
/// corrected (for example drums.mid fixed in Ableton and exported): its notes are placed on the
/// song through the beat grid (beat n of the MIDI = grid beat n), so the DAW's tempo setting does
/// not matter. Matching is onset F-measure with a 50 ms window, per drum group.
/// </summary>
public static class DrumScore
{
    public const double Window = 0.050;

    /// <summary>Reads (group, time in seconds) from a MIDI file whose tick 0 is the grid's beat 0.</summary>
    public static List<(DrumGroup Group, double Time)> ReadTruth(string midiPath, BeatGrid grid)
    {
        var file = MidiFile.Read(midiPath);
        if (file.TimeDivision is not TicksPerQuarterNoteTimeDivision division)
            throw new InvalidDataException("The MIDI file must use ticks per quarter note.");
        var truth = new List<(DrumGroup, double)>();
        foreach (var note in file.GetNotes())
        {
            var group = GroupOfNote(note.NoteNumber);
            if (group is null) continue;
            truth.Add((group.Value, grid.TimeAt((double)note.Time / division.TicksPerQuarterNote)));
        }
        return truth;
    }

    public static DrumGroup GroupOf(DrumLane lane) => lane switch
    {
        DrumLane.Kick => DrumGroup.Kick,
        DrumLane.Snare or DrumLane.Clap => DrumGroup.SnareClap,
        DrumLane.LowTom or DrumLane.MidTom or DrumLane.HighTom => DrumGroup.Toms,
        DrumLane.ClosedHat or DrumLane.OpenHat => DrumGroup.HiHat,
        _ => DrumGroup.Cymbal,
    };

    /// <summary>General MIDI percussion notes to groups; other notes are ignored.</summary>
    public static DrumGroup? GroupOfNote(int note) => note switch
    {
        35 or 36 => DrumGroup.Kick,
        37 or 38 or 39 or 40 => DrumGroup.SnareClap,
        41 or 43 or 45 or 47 or 48 or 50 => DrumGroup.Toms,
        42 or 44 or 46 => DrumGroup.HiHat,
        49 or 51 or 52 or 53 or 55 or 57 or 59 => DrumGroup.Cymbal,
        _ => null,
    };

    /// <summary>Scores within [from, to) seconds; hits outside the window are ignored on both sides.</summary>
    public static List<GroupScore> Compare(IReadOnlyList<(DrumGroup Group, double Time)> truth,
                                           IReadOnlyList<(DrumGroup Group, double Time)> estimate, double from, double to)
    {
        var scores = new List<GroupScore>();
        foreach (var group in Enum.GetValues<DrumGroup>())
        {
            var t = truth.Where(x => x.Group == group && x.Time >= from && x.Time < to).Select(x => x.Time).Order().ToList();
            var e = estimate.Where(x => x.Group == group && x.Time >= from && x.Time < to).Select(x => x.Time).Order().ToList();
            int matched = Match(t, e);
            double precision = e.Count == 0 ? (t.Count == 0 ? 1 : 0) : (double)matched / e.Count;
            double recall = t.Count == 0 ? (e.Count == 0 ? 1 : 0) : (double)matched / t.Count;
            double f = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
            scores.Add(new GroupScore(group, t.Count, e.Count, matched, precision, recall, f));
        }
        return scores;
    }

    /// <summary>One-to-one matching: each estimate takes the nearest free reference within the window.</summary>
    private static int Match(List<double> truth, List<double> estimate)
    {
        var used = new bool[truth.Count];
        int matched = 0;
        foreach (double e in estimate)
        {
            int best = -1;
            for (int j = 0; j < truth.Count; j++)
                if (!used[j] && Math.Abs(truth[j] - e) <= Window && (best < 0 || Math.Abs(truth[j] - e) < Math.Abs(truth[best] - e)))
                    best = j;
            if (best >= 0) { used[best] = true; matched++; }
        }
        return matched;
    }
}
