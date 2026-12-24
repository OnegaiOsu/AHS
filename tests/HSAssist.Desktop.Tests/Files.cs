using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;

namespace HSAssist.Desktop.Tests;

/// <summary>Files as the system gives them to a window: dropped on it, or picked in the window that asks for one (there is none here, the test answers).</summary>
internal static class Files
{
    /// <summary>Lets files go over a place in the window.</summary>
    public static void Drop(this Hand hand, Avalonia.Point at, params string[] files)
    {
        var data = new DataTransfer();
        foreach (string file in files) data.Add(DataTransferItem.CreateFile(Item(file)));
        foreach (var step in new[] { RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop })
            hand.Window.DragDrop(at, step, data, DragDropEffects.Copy, RawInputModifiers.None);
        Ui.Pump(50);
    }

    /// <summary>The next time the window asks for a file it gets this one (null: cancelled). What it asked for is in the list.</summary>
    public static List<FilePickerOpenOptions> Answer(TopLevel window, string? file)
    {
        var asked = new List<FilePickerOpenOptions>();
        var provider = (Made)(object)DispatchProxy.Create<IStorageProvider, Made>();
        provider.Does = (what, arguments) =>
        {
            if (what != nameof(IStorageProvider.OpenFilePickerAsync)) throw new NotSupportedException(what);
            asked.Add((FilePickerOpenOptions)arguments[0]!);
            return Task.FromResult<IReadOnlyList<IStorageFile>>(file is null ? [] : [Item(file)]);
        };
        var field = typeof(TopLevel).GetField("_storageProvider", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(nameof(TopLevel), "_storageProvider");
        field.SetValue(window, provider);
        return asked;
    }

    private static IStorageFile Item(string path)
    {
        var made = DispatchProxy.Create<IStorageFile, Made>();
        ((Made)(object)made).Does = (what, _) => what switch { "get_Path" => new Uri(path), "get_Name" => Path.GetFileName(path), _ => null };
        return made;
    }

    /// <summary>Stands in for one of the toolkit's own interfaces, which are not made to be written by others.</summary>
    public class Made : DispatchProxy
    {
        internal Func<string, object?[], object?> Does { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? arguments) => Does(method!.Name, arguments ?? []);
    }
}
