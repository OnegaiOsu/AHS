using HSAssist.Core.Beats;

namespace HSAssist.Core.Refinement;

/// <summary>A run of whole bars, numbered from 1 like a DAW's bar ruler. <see cref="LastBar"/> is inclusive.</summary>
public sealed record Section(int FirstBar, int LastBar, string Name)
{
    public int Bars => LastBar - FirstBar + 1;

    /// <summary>
    /// The section's span in seconds. It starts 30 ms before its first bar line, so a hit played
    /// right on the downbeat (and detected a few milliseconds early) belongs here, not to the section before.
    /// </summary>
    public (double Start, double End) Span(BeatGrid grid)
    {
        const double lead = 0.030;
        double start = grid.TimeAt((FirstBar - 1) * grid.BeatsPerBar) - lead;
        double end = grid.TimeAt(LastBar * grid.BeatsPerBar) - lead;
        return (start, end);
    }
}

/// <summary>
/// The song cut into sections that cover every bar exactly once. Cuts only fall on bar lines;
/// the edits are the ones the editor offers: split, merge, move a cut, rename.
/// </summary>
public sealed class SongSections
{
    private readonly List<Section> _sections;

    public SongSections(IEnumerable<Section> sections)
    {
        _sections = sections.OrderBy(s => s.FirstBar).ToList();
        Validate();
    }

    public static SongSections Whole(int bars) => new([new Section(1, bars, "Song")]);

    public IReadOnlyList<Section> Items => _sections;
    public int Bars => _sections[^1].LastBar;

    public Section At(int bar) => _sections.First(s => bar >= s.FirstBar && bar <= s.LastBar);

    /// <summary>Splits the section holding <paramref name="bar"/> so a new section starts at that bar.</summary>
    public void Split(int bar, string? name = null)
    {
        var section = At(bar);
        if (bar == section.FirstBar) return;
        int i = _sections.IndexOf(section);
        _sections[i] = section with { LastBar = bar - 1 };
        _sections.Insert(i + 1, new Section(bar, section.LastBar, name ?? $"{section.Name} (2)"));
    }

    /// <summary>Joins section <paramref name="index"/> with the one after it, keeping the first one's name.</summary>
    public void MergeWithNext(int index)
    {
        if (index < 0 || index + 1 >= _sections.Count) throw new ArgumentOutOfRangeException(nameof(index));
        _sections[index] = _sections[index] with { LastBar = _sections[index + 1].LastBar };
        _sections.RemoveAt(index + 1);
    }

    /// <summary>Moves the cut in front of section <paramref name="index"/> so that section starts at <paramref name="firstBar"/>.</summary>
    public void MoveCut(int index, int firstBar)
    {
        if (index <= 0 || index >= _sections.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var before = _sections[index - 1];
        var section = _sections[index];
        if (firstBar <= before.FirstBar || firstBar > section.LastBar)
            throw new ArgumentOutOfRangeException(nameof(firstBar), "A cut must leave both sections at least one bar long.");
        _sections[index - 1] = before with { LastBar = firstBar - 1 };
        _sections[index] = section with { FirstBar = firstBar };
    }

    public void Rename(int index, string name) => _sections[index] = _sections[index] with { Name = name };

    private void Validate()
    {
        if (_sections.Count == 0) throw new ArgumentException("A song needs at least one section.");
        if (_sections[0].FirstBar != 1) throw new ArgumentException("Sections must start at bar 1.");
        for (int i = 0; i < _sections.Count; i++)
        {
            if (_sections[i].LastBar < _sections[i].FirstBar)
                throw new ArgumentException($"Section '{_sections[i].Name}' ends before it starts.");
            if (i > 0 && _sections[i].FirstBar != _sections[i - 1].LastBar + 1)
                throw new ArgumentException($"Sections must follow each other without gaps or overlaps (at '{_sections[i].Name}').");
        }
    }
}
