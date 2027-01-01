using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AHS.Desktop.Midi;

/// <summary>A .mid dropped on the app: from Explorer, or dragged out of a plug-in's own window.</summary>
internal static class MidiDrop
{
    /// <summary>
    /// Lets .mid files be dropped on <paramref name="on"/>; <paramref name="where"/> says which track they are for (null: a new one) and
    /// at what time. Any other file is refused there, unless something on it has taken it.
    /// </summary>
    public static void Accept(Panel on, Studio studio, Func<DragEventArgs, (string? Track, double At)> where, Func<Timeline.TimelinePanel?> timeline)
    {
        on.Background ??= Brushes.Transparent;       // its empty places take a drop too
        DragDrop.SetAllowDrop(on, true);
        on.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = studio.Project is not null && Files(e).Count > 0 ? Effect(e.DragEffects) : DragDropEffects.None;
            e.Handled = true;
        });
        on.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.Handled = true;
            var files = Files(e);
            if (studio.Project is null || files.Count == 0) { e.DragEffects = DragDropEffects.None; return; }
            e.DragEffects = Effect(e.DragEffects);
            if (TopLevel.GetTopLevel(on) is not Window owner) return;
            var (track, at) = where(e);
            // The program they come from waits until this is over, and may delete its files right after: they are read from copies, later.
            string folder = Path.Combine(Path.GetTempPath(), $"ahs-drop-{Guid.NewGuid():N}");
            var copies = new List<string>();
            try { foreach (string file in files) copies.Add(Copy(file, Path.Combine(folder, $"{copies.Count}"))); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                studio.Say($"{Path.GetFileName(files[copies.Count])} can't be read. {x.Message}");
                Remove(folder);
                return;
            }
            studio.Start(async () =>
            {
                try
                {
                    for (int i = 0; i < copies.Count; i++) await MidiImportDialog.Dropped(owner, studio, i == 0 ? track : null, copies[i], at, timeline());
                }
                finally { Remove(folder); }
            });
        });
    }

    /// <summary>The MIDI files among what is dragged.</summary>
    public static List<string> Files(DragEventArgs e) =>
        [.. (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().Where(f => Path.GetExtension(f).ToLowerInvariant() is ".mid" or ".midi")];

    /// <summary>A copy is made, if the program they come from lets us say so.</summary>
    private static DragDropEffects Effect(DragDropEffects allowed) => allowed.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : allowed;

    private static string Copy(string file, string folder)
    {
        string to = Path.Combine(Directory.CreateDirectory(folder).FullName, Path.GetFileName(file));
        // A plug-in may still have it open.
        using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = File.Create(to);
        from.CopyTo(copy);
        return to;
    }

    private static void Remove(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Windows clears its temporary files */ }
    }
}
