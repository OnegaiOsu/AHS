using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The start screen: saved projects (most recent first; double-click or Enter opens one, a right-click also renames or deletes it) and
/// Import a song. A project that does not open is grey and says why; the same double-click then offers what helps.
/// </summary>
public sealed class OpenScreen : Border
{
    private readonly Studio _studio;
    private readonly Action<string> _open;
    private readonly Action _import, _closed;
    private bool _busy;
    private Action _focus = () => { };

    /// <param name="closed">The open project was closed, to be renamed or deleted.</param>
    public OpenScreen(Studio studio, Action<string> open, Action import, Action closed)
    {
        (_studio, _open, _import, _closed) = (studio, open, import, closed);
        Padding = new Thickness(48, 36);
        Build(null);
    }

    private void Build(string? selected)
    {
        var projects = _studio.State.SavedProjects();
        var list = new ListBox
        {
            ItemsSource = projects,
            Background = Look.SurfaceBrush,
            BorderBrush = Look.LineBrush,
            BorderThickness = new Thickness(1),
            MaxHeight = 520,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SavedProject>((p, _) =>
            {
                if (p is null) return new Panel();          // a recycled row with no item yet
                var row = new DockPanel { Margin = new Thickness(4, 3), Background = Brushes.Transparent };
                var when = Look.Dim(p.Saved.ToLocalTime().ToString("d MMM yyyy, HH:mm"), 11);
                DockPanel.SetDock(when, Dock.Right);
                row.Children.Add(when);
                var text = new StackPanel { Spacing = 1 };
                text.Children.Add(Look.Label(p.Name, 14, FontWeight.SemiBold));
                text.Children.Add(Look.Dim(p.Trouble?.Why ?? (p.Instruments is { Count: > 0 } lanes ? string.Join(" · ", lanes) : "no lanes"), 11));
                row.Children.Add(text);
                if (p.Trouble is { } trouble)
                {
                    text.Children[0].Opacity = when.Opacity = 0.45;
                    ((TextBlock)text.Children[1]).TextTrimming = TextTrimming.CharacterEllipsis;
                    ToolTip.SetTip(row, trouble.Why);
                }
                row.ContextMenu = Menu(p);
                return row;
            }),
        };
        SavedProject? Picked() => list.SelectedItem as SavedProject;
        void OpenSelected() { if (Picked() is { } p) _ = Open(p); }
        list.DoubleTapped += (_, _) => OpenSelected();
        list.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || Picked() is not { } p) return;
            if (e.Key == Key.Enter) OpenSelected();
            else if (e.Key == Key.F2) _ = Rename(p);
            else if (e.Key == Key.Delete) _ = Delete(p);
            else return;
            e.Handled = true;
        };
        if (projects.Count > 0) list.SelectedIndex = Math.Max(0, selected is null ? 0 : projects.FindIndex(p => Path.GetFullPath(p.Folder).Equals(Path.GetFullPath(selected), StringComparison.OrdinalIgnoreCase)));

        var openButton = new Button { Content = "Open", Classes = { "primary" }, IsEnabled = projects.Count > 0 };
        openButton.Click += (_, _) => OpenSelected();
        list.SelectionChanged += (_, _) => openButton.Content = Opens(Picked());
        openButton.Content = Opens(Picked());
        var importButton = new Button { Content = Icons.WithLabel("plus", "Import a song…") };
        ToolTip.SetTip(importButton, "The original file is not changed");
        importButton.Click += (_, _) => _import();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(openButton);
        buttons.Children.Add(importButton);
        // Stem separation is the GPU's work on import; off, a song imports in seconds on any computer.
        var stems = new CheckBox { Content = "Split stems on import", IsChecked = AppSettings.Load().SeparateStems, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(stems, "Drum and kit stems (uses the GPU)");
        stems.IsCheckedChanged += (_, _) => (AppSettings.Load() with { SeparateStems = stems.IsChecked == true }).Save();
        buttons.Children.Add(stems);
        var rename = new Button { Content = "Rename…" };
        ToolTip.SetTip(rename, "Rename the selected project (F2)");
        rename.Click += (_, _) => { if (Picked() is { } p) _ = Rename(p); };
        var delete = new Button { Content = "Delete…" };
        ToolTip.SetTip(delete, "Move the selected project to the Recycle Bin (Delete)");
        delete.Click += (_, _) => { if (Picked() is { } p) _ = Delete(p); };
        var foot = new DockPanel();
        if (projects.Count > 0)
        {
            var change = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { rename, delete } };
            DockPanel.SetDock(change, Dock.Right);
            foot.Children.Add(change);
        }
        foot.Children.Add(buttons);

        var column = new StackPanel { Spacing = 12, Width = 640, HorizontalAlignment = HorizontalAlignment.Center };
        column.Children.Add(Look.Label(projects.Count == 0 ? "No projects yet" : $"Projects ({projects.Count})", 14, FontWeight.SemiBold));
        if (projects.Count > 0) column.Children.Add(list);
        column.Children.Add(foot);
        Child = column;
        // The arrow keys and Enter work at once: the focus goes to the selected row (the list itself does not take it).
        _focus = () => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => { if (list.SelectedIndex >= 0) list.ContainerFromIndex(list.SelectedIndex)?.Focus(); }, Avalonia.Threading.DispatcherPriority.Loaded);
        list.AttachedToVisualTree += (_, _) => _focus();
    }

    private ContextMenu Menu(SavedProject p)
    {
        MenuItem Item(string header, Key? key, Action act)
        {
            var item = new MenuItem { Header = header, InputGesture = key is { } k ? new KeyGesture(k) : null };
            item.Click += (_, _) => act();
            return item;
        }
        return new ContextMenu
        {
            ItemsSource = new[]
            {
                Item(Opens(p), Key.Enter, () => _ = Open(p)),
                Item("Rename…", Key.F2, () => _ = Rename(p)),
                Item("Show in folder", null, () => Shell.Reveal(p.Folder)),
                Item("Delete…", Key.Delete, () => _ = Delete(p)),
            },
        };
    }

    /// <summary>What opening a project is called: for one that does not open, what helps.</summary>
    private static string Opens(SavedProject? p) => p?.Trouble switch
    {
        { Backup: not null } => "Open its backup…",
        { NeedsSong: true } => "Find its song…",
        _ => "Open",
    };

    private static string When(ProjectBackup backup) => backup.Made.ToString("d MMM yyyy, HH:mm");

    /// <summary>Asks for a project's song (the tests answer in its place).</summary>
    internal Func<Window, SavedProject, Task<string?>> AskForSong { get; set; } = async (owner, p) =>
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = $"The song of {p.Name}", FileTypeFilter = [MainWindow.SongFiles] });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    };

    /// <summary>Opens a project; one that does not open gets its newest backup or its song back first, if the user wants that.</summary>
    private async Task Open(SavedProject p)
    {
        if (_busy) return;
        if (p.Trouble is { Backup: not null } or { NeedsSong: true })
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (p.Trouble.Backup is { } backup)
            {
                if (!await Confirm.Ask(owner, $"Open the backup from {When(backup)}?", $"{p.Trouble.Why} \"{p.Name}\" goes back to how it was then: what you did after that is not in it. The files it has now are kept in its backups folder.", "Open the backup")) return;
                if (!await Mend(p, () => ProjectRepair.Restore(p.Folder, backup))) return;
            }
            if (p.Trouble.NeedsSong)
            {
                if (await AskForSong(owner, p) is not { } song) return;
                bool same = true;
                if (!await Mend(p, () => same = ProjectRepair.IsItsSong(p.Folder, song))) return;
                if (!same && !await Confirm.Ask(owner, "Use this file?", $"{Path.GetFileName(song)} is not the very file \"{p.Name}\" was made with. Another recording, or one with silence at its start, does not fit the hits: they stay where they are.", "Use it")) return;
                if (!await Mend(p, () => ProjectRepair.UseSong(p.Folder, song))) return;
            }
        }
        _open(p.Folder);
    }

    /// <summary>A step of that, off the window's thread. False: it failed, and that was said. The list shows how far it came.</summary>
    private async Task<bool> Mend(SavedProject p, Action step)
    {
        _busy = true;
        IsEnabled = false;
        try { await Task.Run(step); return true; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            _studio.Say(e.Message);
            return false;
        }
        finally
        {
            _busy = false;
            IsEnabled = true;
            Build(p.Folder);
        }
    }

    private async Task Rename(SavedProject p)
    {
        if (_busy || TopLevel.GetTopLevel(this) is not Window owner) return;
        // The shown name may be the song's (Artist - Title - Mapper), with characters a folder cannot have.
        string now = AppState.Safe(p.Name);
        if (await Prompt.Ask(owner, "Name of the project", now) is not { } name || name.Trim() == now) return;
        if (await Change(p, name) is { } folder) { Build(folder); _studio.Say($"Renamed to {Path.GetFileName(folder)}.", info: true); }
    }

    private async Task Delete(SavedProject p)
    {
        if (_busy || TopLevel.GetTopLevel(this) is not Window owner) return;
        bool open = _studio.State.IsOpen(p.Folder);
        if (!await Confirm.Ask(owner, $"Delete \"{p.Name}\"?", $"Its folder, with the project's own copy of the song, moves to the Recycle Bin: you can restore it from there.{(open ? " The project is open now and is closed first." : "")} Your osu! map stays as it is.", "Delete")) return;
        if (await Change(p, null) is null) return;
        Build(null);
        _studio.Say($"{p.Name} is in the Recycle Bin.", info: true);
    }

    /// <summary>The change itself (null: a name was refused or a file is in use, and that was said). Deleting gives the folder that was.</summary>
    private async Task<string?> Change(SavedProject p, string? name)
    {
        _busy = true;
        IsEnabled = false;
        bool open = _studio.State.IsOpen(p.Folder);
        try { return await _studio.ChangeProject(p.Folder, name) ?? p.Folder; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _studio.Say(e.Message);
            return null;
        }
        finally
        {
            _busy = false;
            IsEnabled = true;
            _focus();
            if (open && !_studio.State.IsOpen(p.Folder)) _closed();
        }
    }
}
