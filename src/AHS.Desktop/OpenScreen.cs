using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AHS.Server;

namespace AHS.Desktop;

/// <summary>
/// The start screen: saved projects (most recent first; double-click or Enter opens one, a right-click also renames or deletes it) and
/// Import a song. A project that does not open has a paler name, not a bold one, and says why; the same double-click then offers what
/// helps. The names are there at once, in an order that stays; what is in the projects' files follows, each in its own row.
/// </summary>
public sealed class OpenScreen : Border
{
    private readonly Studio _studio;
    private readonly Action<string> _open;
    private readonly Action _import, _closed;
    private bool _busy;
    private Action _focus = () => { };

    /// <summary>A project in the list.</summary>
    internal sealed class Entry(SavedProject project)
    {
        public SavedProject Project { get; private set; } = project;
        /// <summary>Its files were read since the list was made.</summary>
        public bool Looked { get; private set; }
        public event Action? Changed;
        public void Found(SavedProject project) { (Project, Looked) = (project, true); Changed?.Invoke(); }
    }

    /// <param name="closed">The open project was closed, to be renamed or deleted.</param>
    public OpenScreen(Studio studio, Action<string> open, Action import, Action closed)
    {
        (_studio, _open, _import, _closed) = (studio, open, import, closed);
        Padding = new Thickness(48, 36);
        Build(null);
    }

    /// <summary>Reads a project's files, off the window's thread.</summary>
    private async Task Read(Entry entry)
    {
        var listed = entry.Project;
        entry.Found(await Task.Run(() => _studio.State.Look(listed)));
    }

    private IReadOnlyList<Entry> _entries = [];
    private async Task ReadAll(IReadOnlyList<Entry> entries, Entry? first)
    {
        foreach (var entry in entries.OrderByDescending(e => e == first))
        {
            // Another list, or another view.
            if (_entries != entries || !_shown) return;
            if (!entry.Looked) await Read(entry);
        }
    }

    private bool _shown = true;
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); _shown = false; }

    /// <summary>A project's row. It is as high before its files were read as after.</summary>
    private Control Row(Entry entry)
    {
        var row = new Border { Background = Brushes.Transparent };
        var opens = new MenuItem();
        void Fill()
        {
            var p = entry.Project;
            var line = new DockPanel { Margin = new Thickness(4, 3) };
            var when = Look.Dim(p.Saved.ToLocalTime().ToString("d MMM yyyy, HH:mm"));
            when.Margin = new Thickness(12, 0, 0, 0);           // a long reason does not run into it
            DockPanel.SetDock(when, Dock.Right);
            line.Children.Add(when);
            var text = new StackPanel { Spacing = 1 };
            var name = Look.Label(p.Name, p.Trouble is null ? FontWeight.SemiBold : FontWeight.Normal);
            // By its colour, not by its opacity: that made it hard to read, most of all on the selected row.
            if (p.Trouble is not null) name.Classes.Add("dim");
            text.Children.Add(name);
            var what = Look.Dim(p.Trouble?.Why ?? (p.Instruments is { Count: > 0 } lanes ? string.Join(" · ", lanes) : entry.Looked || p.Song is not null ? "no lanes" : " "));
            what.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(what);
            line.Children.Add(text);
            ToolTip.SetTip(row, p.Trouble?.Why);
            row.Child = line;
            opens.Header = Opens(p);
        }
        Fill();
        entry.Changed += Fill;
        row.ContextMenu = Menu(entry, opens);
        return row;
    }

    private void Build(string? selected)
    {
        var projects = _studio.State.ListProjects().ConvertAll(p => new Entry(p));
        _entries = projects;
        var list = new ListBox
        {
            ItemsSource = projects,
            Background = Look.SurfaceBrush,
            BorderBrush = Look.LineBrush,
            BorderThickness = new Thickness(1),
            MaxHeight = 520,
            // A recycled row may have no item yet.
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Entry>((entry, _) => entry is null ? new Panel() : Row(entry)),
        };
        Entry? Picked() => list.SelectedItem as Entry;
        void Act(Func<Entry, Task> action) { if (Picked() is { } p) _studio.Start(() => action(p)); }
        void OpenSelected() => Act(Open);
        list.DoubleTapped += (_, _) => OpenSelected();
        list.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || Picked() is null) return;
            if (e.Key == Key.Enter) OpenSelected();
            else if (e.Key == Key.F2) Act(Rename);
            else if (e.Key == Key.Delete) Act(Delete);
            else return;
            e.Handled = true;
        };
        if (projects.Count > 0) list.SelectedIndex = Math.Max(0, selected is null ? 0 : projects.FindIndex(p => Path.GetFullPath(p.Project.Folder).Equals(Path.GetFullPath(selected), StringComparison.OrdinalIgnoreCase)));

        var openButton = new Button { Content = "Open", Classes = { "primary" }, IsEnabled = projects.Count > 0 };
        openButton.Click += (_, _) => OpenSelected();
        void Name() => openButton.Content = Opens(Picked()?.Project);
        list.SelectionChanged += (_, _) => Name();
        foreach (var entry in projects) entry.Changed += () => { if (entry == Picked()) Name(); };
        Name();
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
        ToolTip.SetTip(rename, "Rename (F2)");
        rename.Click += (_, _) => Act(Rename);
        var delete = new Button { Content = "Delete…" };
        ToolTip.SetTip(delete, "Move to the Recycle Bin (Delete)");
        delete.Click += (_, _) => Act(Delete);
        var foot = new DockPanel();
        if (projects.Count > 0)
        {
            var change = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { rename, delete } };
            DockPanel.SetDock(change, Dock.Right);
            foot.Children.Add(change);
        }
        foot.Children.Add(buttons);

        var column = new StackPanel { Spacing = 12, Width = 640, HorizontalAlignment = HorizontalAlignment.Center };
        column.Children.Add(Look.Title(projects.Count == 0 ? "No projects yet" : $"Projects ({projects.Count})"));
        if (projects.Count > 0) column.Children.Add(list);
        column.Children.Add(foot);
        Child = column;
        // The arrow keys and Enter work at once: the focus goes to the selected row (the list itself does not take it).
        _focus = () => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => { if (list.SelectedIndex >= 0) list.ContainerFromIndex(list.SelectedIndex)?.Focus(); }, Avalonia.Threading.DispatcherPriority.Loaded);
        list.AttachedToVisualTree += (_, _) => _focus();
        var first = Picked();
        _studio.Start(() => ReadAll(projects, first));
    }

    /// <param name="opens">Its first item, whose text says what opening means.</param>
    private ContextMenu Menu(Entry p, MenuItem opens)
    {
        MenuItem Item(MenuItem item, Key? key, Action act)
        {
            item.InputGesture = key is { } k ? new KeyGesture(k) : null;
            item.Click += (_, _) => act();
            return item;
        }
        return new ContextMenu
        {
            ItemsSource = new[]
            {
                Item(opens, Key.Enter, () => _studio.Start(() => Open(p))),
                Item(new() { Header = "Rename…" }, Key.F2, () => _studio.Start(() => Rename(p))),
                Item(new() { Header = "Show in folder" }, null, () => Shell.Reveal(p.Project.Folder)),
                Item(new() { Header = "Delete…" }, Key.Delete, () => _studio.Start(() => Delete(p))),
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
    private async Task Open(Entry entry)
    {
        if (_busy) return;
        if (!entry.Looked) { await Read(entry); if (_busy || !_shown) return; }
        var p = entry.Project;
        if (p.Trouble is { Backup: not null } or { NeedsSong: true })
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (p.Trouble.Backup is { } backup)
            {
                if (!await Confirm.Ask(owner, $"Open the backup from {When(backup)}?", $"{p.Trouble.Why} \"{p.Name}\" loses what you did after that. Its files of today stay in its backups folder.", "Open the backup")) return;
                if (!await Mend(p, () => ProjectRepair.Restore(p.Folder, backup))) return;
            }
            if (p.Trouble.NeedsSong)
            {
                if (await AskForSong(owner, p) is not { } song) return;
                bool same = true;
                if (!await Mend(p, () => same = ProjectRepair.IsItsSong(p.Folder, song))) return;
                if (!same && !await Confirm.Ask(owner, "Use this file?", $"{Path.GetFileName(song)} is not the file \"{p.Name}\" was made with. If it starts at another moment, the hits won't fit.", "Use it")) return;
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

    private async Task Rename(Entry entry)
    {
        if (!entry.Looked) await Read(entry);
        if (_busy || TopLevel.GetTopLevel(this) is not Window owner) return;
        var p = entry.Project;
        // The shown name may be the song's (Artist - Title - Mapper), with characters a folder cannot have.
        string now = AppState.Safe(p.Name);
        if (await Prompt.Ask(owner, "Name of the project", now) is not { } name || name.Trim() == now) return;
        if (await Change(p, name) is { } folder) { Build(folder); _studio.Say($"Renamed to {Path.GetFileName(folder)}.", info: true); }
    }

    private async Task Delete(Entry entry)
    {
        if (_busy || TopLevel.GetTopLevel(this) is not Window owner) return;
        var p = entry.Project;
        bool open = _studio.State.IsOpen(p.Folder);
        if (!await Confirm.Ask(owner, $"Delete \"{p.Name}\"?", $"Its folder and its copy of the song go to the Recycle Bin.{(open ? " The project closes first." : "")} Your osu! map stays.", "Delete")) return;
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
