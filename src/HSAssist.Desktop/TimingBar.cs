using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// A line over the arrangement while the map's timing is not the project's: what changed, how much would move, and the button
/// that does it. Also asks which difficulty to follow when the one it followed is gone, and steps through the hits to check
/// after an update.
/// </summary>
public sealed class TimingBar : Border
{
    private readonly TimingFollower _follower;
    private readonly Action<HitToCheck> _show;
    private string? _hidden;
    private int _at = -1;

    /// <param name="show">Brings a hit into view.</param>
    public TimingBar(TimingFollower follower, Action<HitToCheck> show)
    {
        _follower = follower;
        _show = show;
        Background = Look.SurfaceBrush;
        BorderBrush = Look.LineBrush;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(10, 5);
        follower.Changed += Build;
        Build();
    }

    /// <summary>What it says now (the checks).</summary>
    public string Text { get; private set; } = "";

    private void Build()
    {
        var (state, plan) = (_follower.State, _follower.Plan);
        Text = state.State switch
        {
            TimingState.Changed when plan is not null => $"The map's timing changed: {state.What}, {plan.Moving}",
            TimingState.Gone => $"The project follows {state.What}, which is gone or renamed. Which difficulty should it follow?",
            _ when _follower.ToCheck.Count > 0 => _follower.ToCheck.Count == 1 ? "1 hit has no clear place in the new timing: check it" : $"{_follower.ToCheck.Count} hits have no clear place in the new timing: check them",
            _ => "",
        };
        IsVisible = Text.Length > 0 && Text != _hidden;
        if (!IsVisible) { Child = null; _at = -1; if (Text.Length == 0) _hidden = null; return; }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Button B(string text, Action click, bool primary = false)
        {
            var b = new Button { Content = text };
            if (primary) b.Classes.Add("primary");
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
            return b;
        }
        void Later() { _hidden = Text; Build(); }
        if (state.State == TimingState.Changed)
        {
            ToolTip.SetTip(B("Update", _follower.Update, primary: true), "Moves hits, MIDI, automation and the loop with their beats. Backs up the project first; Ctrl+Z undoes it.");
            B("Not now", Later);
        }
        else if (state is { State: TimingState.Gone, Candidates: { } candidates })
        {
            var pick = new ComboBox { ItemsSource = candidates.Select(TimingView.NameOf).ToList(), SelectedIndex = 0, MinWidth = 260, MaxWidth = 420 };
            buttons.Children.Add(pick);
            B("Follow", () => _follower.Follow(candidates[Math.Max(0, pick.SelectedIndex)].Path), primary: true);
            B("Not now", Later);
        }
        else
        {
            B("Show next", () => { if (_follower.ToCheck.Count > 0) _show(_follower.ToCheck[_at = (_at + 1) % _follower.ToCheck.Count]); });
            B("Done", _follower.Checked);
        }
        var row = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(new TextBlock { Text = Text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Look.FlagBrush, [ToolTip.TipProperty] = Text });
        Child = row;
    }
}
