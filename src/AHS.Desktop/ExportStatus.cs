using Avalonia.Controls;
using Avalonia.Media;
using HSAssist.Osu;

namespace HSAssist.Desktop;

/// <summary>
/// The line under the bar of a dry run, a write or a restore: the stage, the track, how much is left, the time left and the memory
/// in use. Each has its place, so that none moves when another gets longer.
/// </summary>
public sealed class ExportStatus : Grid
{
    private readonly TextBlock _stage = Text(0, Look.InkBrush), _track = Text(1, Look.MutedBrush), _left = Text(2, Look.MutedBrush), _time = Text(3, Look.MutedBrush), _memory = Text(4, Look.MutedBrush);
    private readonly TimeLeft _words = new();

    public ExportStatus()
    {
        ColumnDefinitions = new("124,*,124,142,96");
        ColumnSpacing = 8;
        (_track.TextTrimming, _memory.TextAlignment) = (TextTrimming.CharacterEllipsis, TextAlignment.Right);
        Children.AddRange([_stage, _track, _left, _time, _memory]);
    }

    private static TextBlock Text(int column, IBrush colour) => new() { FontSize = TextSize.Text, Foreground = colour, [ColumnProperty] = column };

    /// <param name="at">Where it is (null: it has only begun).</param>
    /// <param name="memory">What AHS and its plug-ins have of memory, in bytes (0: not known).</param>
    /// <param name="waits">It waits for a plug-in: nobody knows how long.</param>
    public void Show(ExportProgress.Reading? at, long memory = 0, bool cancelling = false, bool waits = false)
    {
        _stage.Text = cancelling ? "Cancelling" : Stage(at?.Stage ?? ExportStage.Preparing);
        _track.Text = cancelling ? null : at?.Track;
        ToolTip.SetTip(_track, _track.Text);
        _left.Text = at is { Left: { } left } ? Left(at.Stage, left) : null;
        _time.Text = _words.Say(cancelling || waits ? null : at?.SecondsLeft);
        _memory.Text = memory > 0 ? $"{ComponentsPage.Size(memory)} in use" : null;
    }

    internal static string Stage(ExportStage stage) => stage switch
    {
        ExportStage.Rendering => "Rendering sounds",
        ExportStage.Collecting => "Collecting sounds",
        ExportStage.Mixing => "Mixing files",
        ExportStage.Checking => "Checking the map",
        ExportStage.BackingUp => "Backing up",
        ExportStage.Writing => "Writing files",
        ExportStage.Restoring => "Restoring files",
        _ => "Getting ready",
    };

    internal static string Left(ExportStage stage, int left)
    {
        string one = stage switch { ExportStage.Rendering => "sound", ExportStage.Collecting => "hit", _ => "file" };
        return $"{ExportSummary.N(left)} {one}{(left == 1 ? "" : "s")} left";
    }

    /// <summary>The time left in words, as rough as it is known. Between two of them it stays with the one it said.</summary>
    internal sealed class TimeLeft
    {
        private int _said;

        public string? Say(double? seconds)
        {
            if (seconds is not { } s) { _said = 0; return null; }
            if (_said < Round(s * 0.94) || _said > Round(s * 1.06)) _said = Round(s);
            int minutes = _said / 60;
            return _said switch
            {
                < 10 => "a few seconds left",
                < 60 => $"about {_said} s left",
                < 3600 => $"about {minutes} min left",
                _ => $"about {minutes / 60} h{(minutes % 60 > 0 ? $" {minutes % 60} min" : "")} left",
            };
        }

        /// <summary>To 10 s below a minute, then to minutes, from 20 on to 5 of them, from an hour on to 10.</summary>
        private static int Round(double seconds)
        {
            static int To(double seconds, int step) => (int)Math.Round(seconds / step, MidpointRounding.AwayFromZero) * step;
            return seconds < 7 ? 1 : seconds < 55 ? Math.Max(10, To(seconds, 10)) : seconds < 19.5 * 60 ? Math.Max(60, To(seconds, 60)) : seconds < 57.5 * 60 ? Math.Max(20 * 60, To(seconds, 300)) : Math.Max(3600, To(seconds, 600));
        }
    }
}
