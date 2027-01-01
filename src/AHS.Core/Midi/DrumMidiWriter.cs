using AHS.Core.Beats;
using AHS.Core.Drums;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace AHS.Core.Midi;

/// <summary>
/// Writes drum hits as a Standard MIDI File whose tempo map follows the beat grid, so every
/// grid beat is exactly one quarter note and bars line up with the DAW's bar lines.
/// A quarter note cannot be longer than 16.8 s (3.58 BPM) in a MIDI file: a slower beat is a half or a whole note, and its bar
/// says so in its time signature.
/// Tick 0 is the grid's first bar line (<see cref="BeatGrid.Origin"/>, at or before 0 s), so the
/// song's audio belongs at <see cref="AudioOffsetSeconds"/> after the start of the MIDI file. When the grid begins
/// more than ten minutes before the song, it is the last bar line at or before 0 s.
/// </summary>
public static class DrumMidiWriter
{
    public const int TicksPerQuarter = 960;
    private const int DrumChannel = 9;                 // MIDI channel 10
    private const int NoteTicks = TicksPerQuarter / 8; // a 32nd note

    /// <summary>Where the start of the audio file sits on the MIDI timeline.</summary>
    public static double AudioOffsetSeconds(BeatGrid grid) => -grid.BeatTimes[FirstBeat(grid)];

    private const long SlowestQuarter = 16_777_215;    // microseconds: three bytes in the file
    private const double LongestLead = 600;            // seconds

    /// <summary>The grid beat at tick 0, always the first of a bar.</summary>
    private static int FirstBeat(BeatGrid grid)
    {
        if (grid.Origin >= -LongestLead) return 0;
        int beat = Math.Clamp((int)Math.Floor(grid.BeatPosition(0)), 0, grid.BeatTimes.Count - 2);
        return beat - beat % grid.BeatsPerBar;
    }

    /// <summary>How many quarter notes a beat is written as: 1, or for a slow one 2, 4 and so on.</summary>
    private static int QuartersOf(double seconds)
    {
        int quarters = 1;
        while (quarters < 1024 && Math.Round(seconds * 1_000_000 / quarters) > SlowestQuarter) quarters *= 2;
        return quarters;
    }

    /// <summary>
    /// The time signature of a bar: quarter notes, or half or whole ones when each of its beats is that long. It holds 255 at the
    /// most: a longer bar is written as equal parts, so that its bar lines are still in the file.
    /// </summary>
    private static (byte Numerator, byte Denominator) Signature(long quarters, int each)
    {
        int unit = Math.Min(each, 4);
        long count = quarters / unit;
        long numerator = Math.Min(count, byte.MaxValue);
        while (count % numerator != 0) numerator--;
        return ((byte)numerator, (byte)(4 / unit));
    }

    public static void Write(string path, IReadOnlyList<DrumHit> hits, BeatGrid grid, string trackName = "Drums")
    {
        var conductor = new List<(long Tick, MidiEvent Event)>
        {
            (0, new SequenceTrackNameEvent("Tempo")),
        };
        int first = FirstBeat(grid), beats = grid.BeatTimes.Count - 1 - first;
        var quarters = new int[beats];              // of each beat
        var begins = new long[beats + 1];           // the quarter note each beat begins on
        for (int i = 0; i < beats; i++)
        {
            quarters[i] = QuartersOf(grid.BeatTimes[first + i + 1] - grid.BeatTimes[first + i]);
            begins[i + 1] = begins[i] + quarters[i];
        }
        (byte, byte) lastSignature = default;
        for (long bar = 0; bar < beats; bar += grid.BeatsPerBar)
        {
            int inside = (int)Math.Min(grid.BeatsPerBar, beats - bar), last = quarters[bar + inside - 1];
            long length = begins[bar + inside] - begins[bar] + (long)(grid.BeatsPerBar - inside) * last;    // the grid may end inside a bar
            var signature = Signature(length, quarters.AsSpan((int)bar, inside).ContainsAnyExcept(last) ? 1 : last);
            if (signature == lastSignature) continue;
            conductor.Add((begins[bar] * TicksPerQuarter, new TimeSignatureEvent(signature.Numerator, signature.Denominator)));
            lastSignature = signature;
        }
        long lastTempo = -1;
        for (int i = 0; i < beats; i++)
        {
            double seconds = grid.BeatTimes[first + i + 1] - grid.BeatTimes[first + i];
            // At least one: two red lines may be closer together than that.
            long microsecondsPerQuarter = Math.Clamp((long)Math.Round(seconds * 1_000_000 / quarters[i]), 1, SlowestQuarter);
            if (microsecondsPerQuarter == lastTempo) continue;
            conductor.Add((begins[i] * TicksPerQuarter, new SetTempoEvent(microsecondsPerQuarter)));
            lastTempo = microsecondsPerQuarter;
        }

        // Past the grid's ends its first and last beat go on.
        long Tick(double time)
        {
            double position = grid.BeatPosition(time) - first;
            int beat = Math.Clamp((int)Math.Floor(position), 0, beats - 1);
            return (long)Math.Round((begins[beat] + (position - beat) * quarters[beat]) * TicksPerQuarter);
        }

        var notes = new List<(long Tick, MidiEvent Event)> { (0, new SequenceTrackNameEvent(trackName)) };
        // Lanes that share a note (two kick lanes, say) are one note in the file; a lane with its own note is its own.
        foreach (var lane in hits.GroupBy(h => h.Note ?? h.Lane.GeneralMidiNote()))
        {
            var ticks = lane.Select(h => (Tick: Tick(h.OutputTime), Hit: h)).OrderBy(x => x.Tick).ToList();
            for (int i = 0; i < ticks.Count; i++)
            {
                var (tick, hit) = ticks[i];
                if (i > 0 && tick == ticks[i - 1].Tick) continue;   // two hits snapped onto one slot
                long length = i + 1 < ticks.Count ? Math.Min(NoteTicks, Math.Max(1, ticks[i + 1].Tick - tick - 1)) : NoteTicks;
                var note = (SevenBitNumber)(byte)Math.Clamp(lane.Key, 0, 127);
                var velocity = (SevenBitNumber)(byte)Math.Clamp(Math.Round(1 + 126 * hit.Velocity), 1, 127);
                notes.Add((tick, new NoteOnEvent(note, velocity) { Channel = (FourBitNumber)DrumChannel }));
                notes.Add((tick + length, new NoteOffEvent(note, (SevenBitNumber)0) { Channel = (FourBitNumber)DrumChannel }));
            }
        }

        var file = new MidiFile(ToTrack(conductor), ToTrack(notes))
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(TicksPerQuarter),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        file.Write(path, overwriteFile: true);
    }

    /// <summary>Orders events by tick (note-offs before note-ons at the same tick) and converts to delta times.</summary>
    private static TrackChunk ToTrack(List<(long Tick, MidiEvent Event)> events)
    {
        var track = new TrackChunk();
        long previous = 0;
        foreach (var (tick, midiEvent) in events.OrderBy(e => e.Tick).ThenBy(e => e.Event is NoteOnEvent ? 1 : 0))
        {
            midiEvent.DeltaTime = tick - previous;
            previous = tick;
            track.Events.Add(midiEvent);
        }
        return track;
    }
}
