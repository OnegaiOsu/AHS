using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

public sealed class ExportDialogTests
{
    private static Hand Open(Desk d)
    {
        var dialog = new ExportDialog(d.Studio);
        dialog.Show();
        Ui.Pump(100);
        return new Hand(dialog);
    }

    /// <summary>A track's row in the table: its name's place, and its two lists.</summary>
    private static (TextBlock Name, ComboBox Set, ComboBox Sound) Row(Hand h, string name)
    {
        var text = h.Seen<TextBlock>().Single(t => t.Text == name);
        var row = text.GetVisualAncestors().OfType<Grid>().First();
        var lists = row.Children.OfType<ComboBox>().ToList();
        return (text, lists[0], lists[1]);
    }

    private static void Pick(Hand h, ComboBox list, string item)
    {
        h.Click(list, 30, list.Bounds.Height / 2);
        Ui.Pump(100);
        Assert.True(list.IsDropDownOpen);
        var entry = h.Seen<ComboBoxItem>().Single(i => i.Content as string == item);
        h.Click(entry, 20, entry.Bounds.Height / 2);
        Ui.Pump(100);
    }

    [Fact]
    public void A_sample_set_clicked_in_one_of_several_picked_rows_is_set_for_all_of_them() => Ui.Run(() =>
    {
        using var d = new Desk();
        var h = Open(d);
        h.Click(Row(h, "Kick").Name, 5, 5);
        h.Click(Row(h, "Closed hat").Name, 5, 5, keys: RawInputModifiers.Control);
        var before = OsuEndpoints.SlotFor(d.Project, OsuEndpoints.SettingsOf(d.Project), "snare");
        Pick(h, Row(h, "Kick").Set, "Normal");
        OsuEndpoints.SlotEntry Slot(string lane) => OsuEndpoints.SlotFor(d.Project, OsuEndpoints.SettingsOf(d.Project), lane);
        Assert.Equal(OsuSampleSet.Normal, Slot("kick").Set);
        Assert.Equal(OsuSampleSet.Normal, Slot("hat").Set);
        Assert.Equal(before, Slot("snare"));
        // And again: the rows are still picked.
        Pick(h, Row(h, "Closed hat").Sound, "Clap");
        Assert.Equal(OsuHitsound.Clap, Slot("kick").Sound);
        Assert.Equal(OsuHitsound.Clap, Slot("hat").Sound);
        Assert.Equal(before, Slot("snare"));
        h.Window.Close();
    });
}
