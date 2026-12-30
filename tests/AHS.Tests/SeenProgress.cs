using HSAssist.Osu;

namespace HSAssist.Tests;

/// <summary>An export's progress as someone would see it who looks at every single change.</summary>
internal sealed class SeenProgress
{
    private readonly List<ExportProgress.Reading> _readings = [];
    public ExportProgress Progress { get; }

    public SeenProgress(Action<ExportProgress.Reading>? then = null)
    {
        Progress = new() { Moved = Look };
        void Look()
        {
            ExportProgress.Reading now;
            lock (_readings) _readings.Add(now = Progress!.Now());
            then?.Invoke(now);
        }
    }

    public List<ExportProgress.Reading> Readings { get { lock (_readings) return [.. _readings]; } }

    /// <summary>The stages in their order, each once.</summary>
    public List<ExportStage> Stages => [.. Readings.Select(r => r.Stage).Aggregate(new List<ExportStage>(), (all, stage) => { if (all.Count == 0 || all[^1] != stage) all.Add(stage); return all; })];

    /// <summary>What was left in a stage: at first and at last.</summary>
    public (int First, int Last) Left(ExportStage stage)
    {
        var left = Readings.Where(r => r.Stage == stage).Select(r => r.Left!.Value).ToList();
        return (left[0], left[^1]);
    }

    /// <summary>The bar only goes up and ends full, and what is left in a stage only goes down.</summary>
    public void Holds()
    {
        var seen = Readings;
        Assert.Equal(seen.Select(r => r.Fraction).Order(), seen.Select(r => r.Fraction));
        Assert.Equal(1, seen[^1].Fraction);
        Assert.All(seen.SkipLast(1), r => Assert.True(r.Fraction < 1));
        foreach (var stage in seen.GroupBy(r => r.Stage))
        {
            var left = stage.Where(r => r.Left is not null).Select(r => r.Left!.Value).ToList();
            Assert.Equal(left.OrderDescending(), left);
            Assert.All(left, n => Assert.True(n >= 0));
            if (left.Count > 0 && stage.Key != ExportStage.Rendering) Assert.Equal(0, left[^1]);
        }
        // Once nothing is left to render, the stage is another one: the hits get what is there.
        if (Stages.IndexOf(ExportStage.Rendering) is >= 0 and var at) Assert.Equal(ExportStage.Collecting, Stages[at + 1]);
        Assert.Equal(Stages.Distinct(), Stages);
    }
}
