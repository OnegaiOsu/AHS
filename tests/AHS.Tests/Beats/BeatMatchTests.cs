using HSAssist.Core.Beats;

namespace HSAssist.Tests.Beats;

public sealed class BeatMatchTests
{
    private static BeatGrid Grid(params RedLine[] lines) => new TimingMap(lines, 0, TimingSources.Osu).ToBeatGrid(60);

    /// <summary>Every 1/12 of a beat through the song.</summary>
    private static IEnumerable<double> Places(BeatGrid grid) => Enumerable.Range(0, 1200).Select(i => grid.TimeAt(4 + i / 12.0)).Where(t => t is > 0 and < 59);

    private static double Fraction(double beats) => beats - Math.Floor(beats + 1e-6);

    [Fact]
    public void The_same_grid_moves_nothing()
    {
        var match = new BeatMatch(Grid(new RedLine(123.4, 333.3)), Grid(new RedLine(123.4, 333.3)));
        Assert.True(match.Same);
        foreach (double t in new[] { -3, 0, 1.234567, 59.9, 80 }) Assert.Equal(t, match.Move(t));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(-9.5)]
    public void An_offset_moves_everything_by_it(double by)
    {
        var old = Grid(new RedLine(100, 500));
        var match = new BeatMatch(old, Grid(new RedLine(100 + by, 500)));
        foreach (double t in Places(old)) { Assert.Equal(t + by / 1000, match.Move(t), 9); Assert.True(match.IsClear(t)); }
    }

    [Fact]
    public void A_small_tempo_correction_keeps_the_place_inside_each_beat()
    {
        var old = Grid(new RedLine(0, 60000 / 180.0));
        var next = Grid(new RedLine(0, 60000 / 180.05));
        var match = new BeatMatch(old, next);
        foreach (double t in Places(old))
        {
            Assert.Equal(old.BeatPosition(t), next.BeatPosition(match.Move(t)), 6);
            Assert.True(match.IsClear(t));
        }
        Assert.InRange(59 - match.Move(59), 0.015, 0.018);
    }

    [Theory]
    [InlineData(250, 0)]        // twice as fast
    [InlineData(1000, 0)]       // half as fast
    [InlineData(1000, 500)]     // half as fast, counted from the other beat
    [InlineData(500, 500)]      // the first beat one later
    [InlineData(500, -1500)]
    [InlineData(1500, 0)]       // a third as fast
    [InlineData(750, 0)]        // two beats where there were three
    public void Another_count_of_the_same_song_moves_nothing(double beat, double first)
    {
        var old = Grid(new RedLine(0, 500));
        var match = new BeatMatch(old, Grid(new RedLine(first, beat)));
        foreach (double t in Places(old)) { Assert.Equal(t, match.Move(t), 9); Assert.True(match.IsClear(t)); }
    }

    [Fact]
    public void Half_the_tempo_with_an_offset_moves_everything_by_the_offset()
    {
        var old = Grid(new RedLine(0, 500));
        var match = new BeatMatch(old, Grid(new RedLine(6, 1000)));
        foreach (double t in Places(old)) Assert.Equal(t + 0.006, match.Move(t), 9);
    }

    [Fact]
    public void An_added_red_line_moves_only_what_comes_after_it()
    {
        var old = Grid(new RedLine(0, 500));
        var match = new BeatMatch(old, Grid(new RedLine(0, 500), new RedLine(20005, 500)));
        foreach (double t in Places(old))
        {
            if (t < 20 - 1e-6) Assert.Equal(t, match.Move(t), 9);
            else Assert.Equal(t + 0.005, match.Move(t), 9);
            Assert.True(match.IsClear(t));
        }
    }

    [Fact]
    public void A_beat_with_nothing_close_stays_where_the_song_has_it()
    {
        var old = Grid(new RedLine(0, 500));
        var match = new BeatMatch(old, Grid(new RedLine(200, 500)));
        foreach (double t in Places(old)) { Assert.Equal(t, match.Move(t), 9); Assert.False(match.IsClear(t)); }
    }

    [Fact]
    public void Times_never_change_order()
    {
        var random = new Random(7);
        for (int round = 0; round < 300; round++)
        {
            RedLine[] Lines()
            {
                var lines = new List<RedLine>();
                double at = random.Next(-2000, 9000);
                for (int n = random.Next(1, 5); n > 0; n--) { lines.Add(new RedLine(at, 60000.0 / random.Next(70, 260), random.Next(3, 5))); at += random.Next(300, 20000); }
                return [.. lines];
            }
            BeatGrid old = Grid(Lines()), next = Grid(Lines());
            var match = new BeatMatch(old, next);
            double last = double.NegativeInfinity;
            for (double t = -2; t < 65; t += 0.0137)
            {
                double to = match.Move(t);
                Assert.True(to > last - 2e-6, $"round {round}: {t} went to {to}, before {last}");
                Assert.True(Math.Abs(to - t) <= 0.25 * 60 / 70 + 1e-6, $"round {round}: {t} moved {to - t}");
                last = to;
            }
        }
    }
}
