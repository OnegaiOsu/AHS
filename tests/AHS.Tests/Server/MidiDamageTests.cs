using System.Diagnostics;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>MIDI files that are damaged come in as far as they make sense, or say that they are damaged: never another error, and never nothing. No file takes long.</summary>
[Collection("Alone")]
public sealed class MidiDamageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsassist-midi-{Guid.NewGuid():N}");
    public MidiDamageTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var grid = new BeatGrid([.. Enumerable.Range(0, 33).Select(i => i * 0.5)], 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }], PlacedOnly = true, FormatVersion = ProjectFormat.Current, AudioHash = "test" };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    /// <summary>A file written by hand, with what the other two do not have: running status, tempo changes, controllers, aftertouch, bends, a system message, texts, signatures.</summary>
    private static byte[] ByHand()
    {
        byte[] track =
        [
            0x00, 0xFF, 0x03, 0x04, (byte)'L', (byte)'e', (byte)'a', (byte)'d',
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x59, 0x02, 0x00, 0x00,
            0x00, 0xFF, 0x54, 0x05, 0x60, 0x00, 0x00, 0x00, 0x00,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xF0, 0x05, 0x7E, 0x7F, 0x09, 0x01, 0xF7,
            0x00, 0xC0, 0x05, 0x00, 0xB0, 0x07, 0x64, 0x00, 0x0A, 0x40,
            0x00, 0x90, 0x3C, 0x64, 0x60, 0x3C, 0x00, 0x00, 0x40, 0x50, 0x00, 0x43, 0x50, 0x81, 0x40, 0x40, 0x00, 0x00, 0x43, 0x00,
            0x00, 0xE0, 0x00, 0x50, 0x10, 0xD0, 0x30, 0x10, 0xA0, 0x3C, 0x20,
            0x00, 0xFF, 0x51, 0x03, 0x05, 0x16, 0x15,
            0x00, 0x99, 0x24, 0x7F, 0x60, 0x89, 0x24, 0x40, 0x00, 0x99, 0x26, 0x70, 0x60, 0x89, 0x26, 0x40,
            0x00, 0xFF, 0x7F, 0x03, 0x00, 0x00, 0x41,
            0x10, 0xFF, 0x2F, 0x00,
        ];
        return [(byte)'M', (byte)'T', (byte)'h', (byte)'d', 0, 0, 0, 6, 0, 0, 0, 1, 0, 0x60, (byte)'M', (byte)'T', (byte)'r', (byte)'k', 0, 0, (byte)(track.Length >> 8), (byte)track.Length, .. track];
    }

    private List<byte[]> Whole() =>
    [
        ByHand(),
        File.ReadAllBytes(MidiFiles.Write(Path.Combine(_folder, "one.mid"), 1, ("Lead", [(1, 80, [60, 62, 64])]), ("Kit", [(10, null, [36, 38, 42, 81])]))),
        File.ReadAllBytes(MidiFiles.Write(Path.Combine(_folder, "old.mid"), 0, ("Old", [(1, 0, [60, 64]), (2, 33, [40]), (10, null, [36, 38])]))),
    ];

    private static byte[] Damage(byte[] whole, Random random)
    {
        var bytes = whole.ToList();
        for (int left = random.Next(1, 5); left > 0 && bytes.Count > 1; left--)
        {
            int at = random.Next(bytes.Count);
            switch (random.Next(6))
            {
                case 0: bytes[at] = (byte)random.Next(256); break;
                case 1: bytes[at] ^= (byte)(1 << random.Next(8)); break;
                case 2: bytes[at] = random.Next(2) == 0 ? (byte)0xFF : (byte)0; break;
                case 3: bytes.RemoveRange(at, Math.Min(random.Next(1, 12), bytes.Count - at)); break;
                case 4: bytes.InsertRange(at, Enumerable.Range(0, random.Next(1, 8)).Select(_ => (byte)random.Next(256))); break;
                case 5: bytes.RemoveRange(at, bytes.Count - at); break;
            }
        }
        return [.. bytes];
    }

    [Fact]
    public void A_damaged_file_comes_in_or_says_that_it_is_damaged()
    {
        int count = int.TryParse(Environment.GetEnvironmentVariable("HSASSIST_FUZZ"), out int n) ? n : 3000;
        var random = new Random(17);
        var whole = Whole();
        var p = Open();
        string file = Path.Combine(_folder, "damaged.mid");
        int came = 0, none = 0, said = 0;
        var clock = new Stopwatch();
        for (int i = 0; i < count; i++)
        {
            byte[] bytes = Damage(whole[i % whole.Count], random);
            File.WriteAllBytes(file, bytes);
            string which = $"file {i}: {Convert.ToHexString(bytes)}";
            clock.Restart();
            MidiFileParts parts;
            try { parts = MidiImport.Read(file); }
            catch (InvalidDataException e) { Assert.StartsWith("It ", e.Message); Assert.Throws<InvalidDataException>(() => MidiTracks.Read(file)); said++; continue; }
            catch (Exception e) { Assert.Fail($"{which}\n{e}"); throw; }
            if (parts.Parts.Count == 0) { none++; continue; }
            // Every fourth: by beats or in seconds, on one track or on several.
            var options = new MidiImportOptions(i % 2 == 0, null, null, i % 4 < 2, i % 8 < 4);
            try
            {
                var (tracks, result, _) = MidiImport.Import(p, [], null, file, i % 3, options);
                Assert.True(result.Notes + result.Hits + result.UnmatchedDrums.Count > 0, which);
                Assert.All(tracks.SelectMany(t => t.Clips!), c => Assert.True(double.IsFinite(c.Start + c.Length) && c.Notes.All(x => double.IsFinite(x.Time + x.Length) && x is { Length: > 0, Pitch: >= 0 and <= 127, Velocity: > 0 and <= 1 }), which));
                MidiTracks.SaveAll(p, tracks);
                Assert.Equal(tracks.Count, MidiTracks.Load(p).Tracks.Count);
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException) { Assert.Fail($"{which}\n{e}"); }
            Assert.True(clock.ElapsedMilliseconds < 2000, $"{clock.ElapsedMilliseconds} ms for {which}");
            came++;
        }
        Assert.True(came > count / 10 && said > count / 10, $"{came} came in, {said} said why, {none} without notes");
        if (n > 0) File.WriteAllText(Path.Combine(Path.GetTempPath(), "fuzz.txt"), $"{came} came in, {said} said why, {none} without notes");
    }
}
