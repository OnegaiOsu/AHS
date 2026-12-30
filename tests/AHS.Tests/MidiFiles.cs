using NAudio.Midi;

namespace HSAssist.Tests;

/// <summary>MIDI files made up for the tests.</summary>
internal static class MidiFiles
{
    /// <summary>A .mid whose tracks have a name each and notes on the channels given (one note at the start of each beat).</summary>
    public static string Write(string path, int type, params (string? Name, (int Channel, int? Program, int[] Pitches)[] Parts)[] tracks)
    {
        var events = new MidiEventCollection(type, 480);
        for (int t = 0; t < tracks.Length; t++)
        {
            events.AddTrack();
            if (t == 0) events[0].Add(new TempoEvent(500_000, 0));
            if (tracks[t].Name is { } name) events[t].Add(new TextEvent(name, MetaEventType.SequenceTrackName, 0));
            foreach (var (channel, program, pitches) in tracks[t].Parts)
            {
                if (program is { } patch) events[t].Add(new PatchChangeEvent(0, channel, patch));
                for (int i = 0; i < pitches.Length; i++)
                {
                    var on = new NoteOnEvent(480 * i, channel, pitches[i], 100, 240);
                    events[t].Add(on);
                    events[t].Add(on.OffEvent);
                }
            }
            events[t].Add(new MetaEvent(MetaEventType.EndTrack, 0, 480 * 100));
        }
        events.PrepareForExport();
        MidiFile.Export(path, events);
        return path;
    }

    /// <summary>55 tracks as a program writes them that ignores channels: 1 to 16, and 1 again.</summary>
    public static string Tracks55(string path) => Write(path, 1, [.. Enumerable.Range(1, 55).Select(i => ((string?)$"Layer {i}", new[] { ((i - 1) % 16 + 1, (int?)null, new[] { 40 + i % 30, 60 }) }))]);
}
