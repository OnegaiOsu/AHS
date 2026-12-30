using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HSAssist.Core.IO;
using HSAssist.Core.Refinement;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>Renaming a saved project and moving it to the Recycle Bin. A project is its folder, so its name is the folder's.</summary>
public static class ProjectFolders
{
    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })];
    private const int LongestName = 120;

    /// <summary>What is wrong with a project's new name (null: nothing).</summary>
    public static string? Problem(string folder, string name) => Problem(Path.GetDirectoryName(Full(folder))!, name, own: Full(folder));

    /// <summary>What is wrong with the name of a project that is to be made in a folder (null: nothing).</summary>
    /// <param name="own">The project that has the name already, when it is being renamed: that one is not in its way.</param>
    internal static string? Problem(string root, string name, string? own)
    {
        name = name.Trim();
        if (name.Length == 0) return "Give the project a name.";
        var bad = name.Where(c => Path.GetInvalidFileNameChars().Contains(c)).Distinct().ToList();
        if (bad.Count > 0) return $"A project's name can't contain {string.Join(" ", bad.Select(c => char.IsControl(c) ? "line breaks" : c.ToString()).Distinct())}";
        if (name.EndsWith('.')) return "A project's name can't end with a full stop.";
        if (Reserved.Contains(name.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase)) return $"Windows keeps the name \"{name}\" for itself.";
        if (name.Length > LongestName) return $"That name is too long ({name.Length} characters, {LongestName} at most).";
        string target = Path.Combine(root, name);
        bool same = target.Equals(own, StringComparison.OrdinalIgnoreCase);
        return !same && (Directory.Exists(target) || File.Exists(target)) ? $"There is already a project named \"{name}\"." : null;
    }

    private static string Full(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    private static string Target(string folder, string name) => Path.Combine(Path.GetDirectoryName(Full(folder))!, name.Trim());

    /// <summary>
    /// Gives a project's folder a new name, and what its files say about their own places with it (the song, copied samples,
    /// the export's plan). The project must not be open. Returns the folder's new path.
    /// </summary>
    public static string Rename(string folder, string name)
    {
        if (Problem(folder, name) is { } problem) throw new ArgumentException(problem);
        string from = Full(folder), to = Target(folder, name);
        if (from == to) return from;
        RequireProject(from);
        RequireFree(from);
        ChainEndpoints.Written(from);
        try { Directory.Move(from, to); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new IOException($"\"{Path.GetFileName(from)}\" was not renamed: another program uses it.", e); }
        foreach (string file in Directory.EnumerateFiles(to, "*.json", SearchOption.AllDirectories)) Repoint(file, from, to);
        return to;
    }

    /// <summary>The paths into a project's old folder that one of its files holds, now into the new one. A file that cannot be read stays as it is.</summary>
    private static void Repoint(string file, string from, string to)
    {
        try
        {
            string inside = from + Path.DirectorySeparatorChar;
            bool any = false;
            string New(string text)
            {
                // As Windows reads it: the same place can be written with either kind of slash.
                if (!Path.IsPathFullyQualified(text) || !PathRule.Allows(text, from)) return text;
                string full = Path.GetFullPath(text);
                if (!full.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) return text;
                any = true;
                return to + Path.DirectorySeparatorChar + full[inside.Length..];
            }
            // Its time stays: the list of projects goes by when one was worked on.
            var time = File.GetLastWriteTimeUtc(file);
            if (Path.GetFileName(file).Equals(ChainFile.DefaultName, StringComparison.OrdinalIgnoreCase) && new FileInfo(file).Length >= StateStore.Large)
            {
                // With a synth's samples in it, hundreds of megabytes: only the plug-ins' own files are paths.
                var chains = ChainFile.Load(file);
                ChainDevice Moved(ChainDevice d) => New(d.Path) is var path && path == d.Path ? d : d with { Path = path };
                var moved = new ChainFile(chains.Lanes.ToDictionary(kv => kv.Key, kv => kv.Value with { Devices = [.. kv.Value.Devices.Select(Moved)], Instrument = kv.Value.Instrument is { } i ? Moved(i) : null }));
                if (!any) return;
                moved.Save(file);
                File.SetLastWriteTimeUtc(file, time);
                return;
            }
            JsonNode? Walk(JsonNode? node) => node switch
            {
                JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(New(kv.Key), Walk(kv.Value)))),
                JsonArray a => new JsonArray([.. a.Select(Walk)]),
                JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(New(v.GetValue<string>())),
                _ => node?.DeepClone(),
            };
            var next = Walk(JsonNode.Parse(File.ReadAllText(file)));
            if (!any || next is null) return;
            AtomicFile.WriteAllText(file, next.ToJsonString(new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.SetLastWriteTimeUtc(file, time);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { /* opening finds the song and the samples by their names */ }
    }

    /// <summary>Moves a project to the Recycle Bin, or throws and leaves it whole. The project must not be open.</summary>
    public static void Delete(string folder) => Delete(folder, RecycleBin.Move);

    internal static void Delete(string folder, Func<string, string?> recycle)
    {
        string full = Full(folder);
        RequireProject(full);
        RequireFree(full);
        // One that cannot be saved any more can still be deleted.
        try { ChainEndpoints.Written(full); }
        catch (IOException) { }
        if (recycle(full) is { } problem) throw new IOException($"\"{Path.GetFileName(full)}\" was not deleted: {problem}");
        ChainSaves.Forget(Path.Combine(full, ChainFile.DefaultName));
    }

    private static void RequireProject(string folder)
    {
        if (!Directory.Exists(folder) || !File.Exists(Path.Combine(folder, RefineFile.DefaultName)) && ProjectRepair.Look(folder).Trouble?.Backup is null) throw new InvalidOperationException($"\"{Path.GetFileName(folder)}\" is missing.");
    }

    internal static void RequireFree(string folder)
    {
        if (ProjectHold.IsHeld(folder)) throw new InvalidOperationException($"\"{Path.GetFileName(folder)}\" is open in another AHS window: close it there first.");
    }
}

/// <summary>Tells every AHS running on this computer that a project is open, for as long as this lives. Nothing is written into the project.</summary>
public sealed class ProjectHold : IDisposable
{
    private readonly Mutex _mark;

    public ProjectHold(string folder) => _mark = new Mutex(false, NameOf(folder));

    public static bool IsHeld(string folder)
    {
        if (!Mutex.TryOpenExisting(NameOf(folder), out var there)) return false;
        there.Dispose();
        return true;
    }

    private static string NameOf(string folder) =>
        @"Local\AHS project " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant())))[..32];

    public void Dispose() => _mark.Dispose();
}
