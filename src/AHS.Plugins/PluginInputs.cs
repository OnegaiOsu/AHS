using System.Text.Json;

namespace AHS.Plugins;

/// <summary>
/// How many input channels the plug-ins have here, once they were asked (1: it hears the middle of both sides). It is part of the names
/// of what was rendered through such a one (<see cref="LaneChain.Key"/>). Kept beside the list of plug-ins, for the file as it is now:
/// after an update of the plug-in it is asked again.
/// </summary>
public static class PluginInputs
{
    private sealed record Known(string ClassId, long Size, DateTime Modified, int Inputs);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly object Gate = new();
    private static string? _file;
    private static Dictionary<(string ClassId, long Size, DateTime Modified), int> _known = [];

    public const string FileName = "plugin-inputs.json";

    /// <summary>Its input channels. Null: it was not asked yet, or is not installed.</summary>
    public static int? Of(string path, string classId)
    {
        if (This(path, classId) is not { } plugin) return null;
        lock (Gate) return Read().TryGetValue(plugin, out int inputs) ? inputs : null;
    }

    /// <summary>What a plug-in said when it was asked.</summary>
    public static void Note(string path, string classId, int inputs)
    {
        if (This(path, classId) is not { } plugin) return;
        lock (Gate)
        {
            var known = Read();
            if (known.TryGetValue(plugin, out int before) && before == inputs) return;
            known[plugin] = inputs;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                string temp = _file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(known.Select(k => new Known(k.Key.ClassId, k.Key.Size, k.Key.Modified, k.Value)), Json));
                File.Move(temp, _file!, overwrite: true);
            }
            // It is known until the app ends, and asked again after that.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static (string, long, DateTime)? This(string path, string classId)
    {
        if (PluginList.Installed.FileOf(path, classId) is not { } file) return null;
        var info = new FileInfo(PluginScanner.Binary(file));
        return info.Exists ? (classId.ToUpperInvariant(), info.Length, info.LastWriteTimeUtc) : null;
    }

    private static Dictionary<(string ClassId, long Size, DateTime Modified), int> Read()
    {
        string file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(PluginList.Installed.File))!, FileName);
        if (file == _file) return _known;
        Dictionary<(string, long, DateTime), int> known = [];
        try
        {
            if (File.Exists(file))
                foreach (var k in JsonSerializer.Deserialize<List<Known>>(File.ReadAllText(file), Json) ?? []) known[(k.ClassId, k.Size, k.Modified)] = k.Inputs;
        }
        // Damaged: they are asked again.
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { known = []; }
        (_file, _known) = (file, known);
        return known;
    }
}
