using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// A project's last dry run, kept while the app runs: the export window is closed for every look at the timeline, and has
/// it again when it opens.
/// </summary>
internal sealed class KeptDryRun
{
    /// <summary>What it was made from (<see cref="StateOf"/>).</summary>
    private readonly string _state;
    /// <summary>What <see cref="Clicks"/> is of: the project's state and the maps.</summary>
    private (string Project, string Maps)? _clicksOf;

    public KeptDryRun(ApplyPlan plan, ExportSummary summary, string state)
    {
        (Plan, Summary, _state) = (plan, summary, state);
        Clicks = plan.Difficulties.ToDictionary(d => d.FileName, d => new OsuEndpoints.Unheard(d.Clicks.Count, d.SilentClicks), StringComparer.OrdinalIgnoreCase);
        if (!MapsetApply.MapsChanged(plan)) _clicksOf = (state, MapsetApply.MapsText(plan.Options.MapsetFolder));
    }

    public ApplyPlan Plan { get; }
    public ExportSummary Summary { get; }

    /// <summary>The clicks without a sound of the project's, by difficulty (file name), as <see cref="LookAgain"/> last found them.</summary>
    public Dictionary<string, OsuEndpoints.Unheard> Clicks { get; private set; }

    /// <summary>The click (its difficulty and time) the window was last closed for.</summary>
    public (string Difficulty, double Ms)? Visited { get; set; }
    /// <summary>The difficulties whose clicks all show, not only the first ones.</summary>
    public HashSet<string> Whole { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether it still is what a dry run would find, and can be written.</summary>
    public bool Current(Studio studio, ProjectSession p) => _state == StateOf(studio, p) && OsuEndpoints.CanWrite(p, Plan) && !MapsetApply.MapsChanged(Plan);

    /// <summary>Looks again which clicks have no sound, if the project or a map changed since. True: <see cref="Clicks"/> is another now.</summary>
    public async Task<bool> LookAgain(Studio studio, ProjectSession p)
    {
        var now = (StateOf(studio, p), MapsetApply.MapsText(Plan.Options.MapsetFolder));
        if (now == _clicksOf) return false;
        var mutes = studio.Mutes;
        Clicks = await Task.Run(() => OsuEndpoints.ClicksWithoutSound(p, Plan, mutes));
        _clicksOf = now;
        return true;
    }

    /// <summary>Everything an export of the project depends on, but the mapset itself: its files, the export's settings, the tracks switched off.</summary>
    public static string StateOf(Studio studio, ProjectSession p) =>
        string.Join('\n', ProjectHistory.StampsOf(p.OutDir), OsuEndpoints.TextOf(OsuEndpoints.SettingsOf(p)), string.Join('|', studio.Mutes.Muted.Order(StringComparer.Ordinal)));
}
