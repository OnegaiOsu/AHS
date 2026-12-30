using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace HSAssist.Core.Midi;

/// <summary>
/// Writes drum hits as a Standard MIDI File whose tempo map follows the beat grid, so every
/// grid beat is exactly one quarter note and bars line up with the DAW's bar lines.
/// Tick 0 is the grid's first bar line (<see cref="BeatGrid.Origin"/>, at or before 0 s), so the
/// song's audio belongs at <see cref="AudioOffsetSeconds"/> after the start of the MIDI file.
/// </summary>
public static class DrumMidiWriter
{
    public const int TicksPerQuarter = 960;
    private const int DrumChannel = 9;                 // MIDI channel 10
    private const int NoteTicks = TicksPerQuarter / 8; // a 32nd note

    /// <summary>Where the start of the audio file sits on the MIDI timeline.</summary>
    public static double AudioOffsetSeconds(BeatGrid grid) => -grid.Origin;

    public static void Write(string path, IReadOnlyList<DrumHit> hits, BeatGrid grid, string trackName = "Drums")
    {
        var conductor = new List<(long Tick, MidiEvent Event)>
        {
            (0, new SequenceTrackNameEvent("Tempo")),
            (0, new TimeSignatureEvent((byte)grid.BeatsPerBar, 4)),
        };
        long lastTempo = -1;
        for (int beat = 0; beat + 1 < grid.BeatTimes.Count; beat++)
        {
            long microsecondsPerQuarter = (long)Math.Round((grid.BeatTimes[beat + 1] - grid.BeatTimes[beat]) * 1_000_000);
            if (microsecondsPerQuarter == lastTempo) continue;
            conductor.Add((beat * (long)TicksPerQuarter, new SetTempoEvent(microsecondsPerQuarter)));
            lastTempo = microsecondsPerQuarter;
        }

        var notes = new List<(long Tick, MidiEvent Event)> { (0, new SequenceTrackNameEvent(trackName)) };
        // Lanes that share a note (two kick lanes, say) are one note in the file; a lane with its own note is its own.
        foreach (var lane in hits.GroupBy(h => h.Note ?? h.Lane.GeneralMidiNote()))
        {
            var ticks = lane.Select(h => (Tick: Tick(grid, h.OutputTime), Hit: h)).OrderBy(x => x.Tick).ToList();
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

    private static long Tick(BeatGrid grid, double time) => (long)Math.Round(grid.BeatPosition(time) * TicksPerQuarter);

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
