using HSAssist.Core.Audio;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>osu!'s volumes as they were measured, and what the export makes of a moment that no line can carry.</summary>
public sealed class OsuVolumeTests
{
    [Fact]
    public void The_slots_are_as_loud_as_the_recorded_plays_had_them()
    {
        Assert.Equal([0.80, 0.85, 1.00, 0.85], new[] { OsuHitsound.Normal, OsuHitsound.Whistle, OsuHitsound.Finish, OsuHitsound.Clap }.Select(s => s.Level()));
        Assert.Equal((0.08, 1.0), (OsuVolume.Floor, OsuVolume.Tick));
    }

    [Fact]
    public void A_line_and_its_files_together_are_what_was_asked_for_at_both_ends()
    {
        for (double db = -60; db <= 18; db += 0.25)
        {
            double loudest = Math.Pow(10, db / 20), files = LineBoost.Of(loudest), line = LineBoost.Line(loudest);
            Assert.Equal(loudest, files * line, loudest * 0.012);
            Assert.InRange(line, OsuVolume.Floor, 1);
            double steps = 20 * Math.Log10(files) / LineBoost.StepDb;           // few files: the lines have the rest
            Assert.Equal(Math.Round(steps), steps, 6);
            if (loudest is >= OsuVolume.Floor and <= 1) Assert.Equal((1, loudest), (files, line));
            else Assert.Equal(loudest > 1, files > 1);
        }
        Assert.Equal((1, OsuVolume.Floor), (LineBoost.Of(0), LineBoost.Line(0)));
    }
}
