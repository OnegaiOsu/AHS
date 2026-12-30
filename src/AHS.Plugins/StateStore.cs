using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSAssist.Plugins;

/// <summary>
/// Very large settings of plug-ins, each once, in files that last as long as the app runs. A synth may keep its samples in its settings:
/// one preset of Serum 2 is 114 MB, 300 MB as text in memory, and the app and the plug-in host made a copy of that for every message,
/// comparison and step to undo, until the computer had no memory left. Such settings are a short name everywhere (<see cref="Keep"/>),
/// and are read only where they are used: as a plug-in gets them, and as a project is saved. A project's own file has them whole.
/// </summary>
public static class StateStore
{
    /// <summary>Settings from this size on are kept here, bytes. Smaller ones stay text, which can be compared value by value (<see cref="PluginState"/>).</summary>
    public const int Large = 8 << 20;
    /// <summary>More than this in all, bytes: the ones not used for the longest time go.</summary>
    internal const long Most = 4L << 30;
    /// <summary>But none that was used so short ago.</summary>
    private static readonly TimeSpan InUse = TimeSpan.FromMinutes(10);

    // No base64 has an @ in it.
    private const string Mark = "@state:", Extension = ".state";

    private static readonly object Gate = new();
    private static string? _folder;

    /// <summary>Where they are. The app has a folder of its own, which goes with it; a plug-in host is told its app's.</summary>
    public static string Folder
    {
        get { lock (Gate) return _folder ??= Own(); }
        set { lock (Gate) _folder = value; }
    }

    private static string Own()
    {
        string own = Own(Everyones);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove(own);
        return own;
    }

    private static string Everyones => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSAssist", "states");

    /// <summary>This process's folder, named by its number: several copies of the app may run.</summary>
    internal static string Own(string all)
    {
        string own = Path.Combine(all, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        // One of a program that had this number before.
        Remove(own);
        return own;
    }

    /// <summary>The folders of copies of the app that do not run any more go: one that crashed left hundreds of megabytes. Done as the app starts, beside everything else.</summary>
    public static void Tidy() => Tidy(Everyones);

    internal static void Tidy(string all)
    {
        try
        {
            if (Directory.Exists(all))
                foreach (string folder in Directory.EnumerateDirectories(all))
                    if (int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out int app) && !Runs(app, folder)) Remove(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
    }

    /// <summary>The program that wrote into the folder still runs. One that was started after that only has its number.</summary>
    private static bool Runs(int id, string folder)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.StartTime.ToUniversalTime() < Directory.GetLastWriteTimeUtc(folder) + TimeSpan.FromSeconds(1);
        }
        catch (ArgumentException) { return false; }
        // It ended just now, or tells nobody when it began.
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return true; }
    }

    private static void Remove(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
    }

    /// <summary>These settings are a name, and the store has them.</summary>
    public static bool IsKept(string state) => state.StartsWith(Mark, StringComparison.Ordinal);

    /// <summary>They can be read. Asked while they are in use, this keeps them from being cleared away.</summary>
    public static bool Has(string state)
    {
        if (!IsKept(state)) return true;
        var file = new FileInfo(FileOf(DigestOf(state)));
        if (!file.Exists || file.Length != LengthOf(state)) return false;
        if (DateTime.UtcNow - file.LastWriteTimeUtc > InUse / 4) Use(file.FullName);
        return true;
    }

    /// <summary>A plug-in's settings as everything else handles them: base64, or a name when they are large. The same settings have the same name.</summary>
    public static string Keep(ReadOnlySpan<byte> state)
    {
        if (state.Length < Large) return Convert.ToBase64String(state);
        string digest = Digest(state);
        string file = FileOf(digest);
        try
        {
            if (new FileInfo(file) is not { Exists: true } there || there.Length != state.Length)
            {
                Directory.CreateDirectory(Folder);
                MakeRoom(state.Length);
                string temp = $"{file}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1)) to.Write(state);
                    File.Move(temp, file, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            else Use(file);
        }
        // No room on the disk: as before, in memory.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Convert.ToBase64String(state); }
        return FormattableString.Invariant($"{Mark}{digest}:{state.Length}");
    }

    /// <summary>The settings themselves.</summary>
    public static byte[] Bytes(string state)
    {
        if (!IsKept(state)) return Convert.FromBase64String(state);
        using var from = Open(state);
        byte[] all = GC.AllocateUninitializedArray<byte>(checked((int)from.Length));
        from.ReadExactly(all);
        return all;
    }

    /// <summary>SHA-256 of the settings' base64: what names the sounds rendered with them (<see cref="ChainFile.StateDigest"/>).</summary>
    internal static string DigestOf(string kept) => kept.Substring(Mark.Length, 64);

    public static long LengthOf(string kept) => long.Parse(kept.AsSpan(Mark.Length + 65), NumberStyles.None, CultureInfo.InvariantCulture);

    private static FileStream Open(string kept)
    {
        string file = FileOf(DigestOf(kept));
        try
        {
            var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
            if (from.Length != LengthOf(kept))
            {
                from.Dispose();
                throw new InvalidOperationException("A plug-in's settings are damaged in AHS's files.");
            }
            Use(file);
            return from;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Not an IOException: trying again does not bring them back.
            throw new InvalidOperationException("A plug-in's settings are missing from AHS's files.", e);
        }
    }

    private static string FileOf(string digest) => Path.Combine(Folder, digest + Extension);

    private static void Use(string file)
    {
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* in use this moment */ }
    }

    private static void MakeRoom(long more)
    {
        var all = new DirectoryInfo(Folder).GetFiles("*" + Extension).OrderBy(f => f.LastWriteTimeUtc).ToList();
        long have = all.Sum(f => f.Length) + more;
        foreach (var old in all)
        {
            if (have <= Most || DateTime.UtcNow - old.LastWriteTimeUtc < InUse) return;
            long length = old.Length;
            try { old.Delete(); have -= length; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* being read */ }
        }
    }

    // A multiple of 3: the pieces' base64 is the whole's.
    private const int Piece = 3 << 16;

    private static string Digest(ReadOnlySpan<byte> state)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] text = ArrayPool<byte>.Shared.Rent(Base64.GetMaxEncodedToUtf8Length(Piece));
        for (int at = 0; at < state.Length; at += Piece)
        {
            Base64.EncodeToUtf8(state[at..Math.Min(state.Length, at + Piece)], text, out _, out int written);
            hash.AppendData(text, 0, written);
        }
        ArrayPool<byte>.Shared.Return(text);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Among the converters of a text that has the names in it (<see cref="ChainFile.ToNamed"/>). It converts nothing: options that are otherwise the same are taken for each other.</summary>
    internal static readonly JsonConverter ByName = new Marker();
    private sealed class Marker : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => false;
        public override JsonConverter? CreateConverter(Type type, JsonSerializerOptions options) => null;
    }

    /// <summary>In a project's file the settings are whole, whatever their size, as they always were.</summary>
    internal sealed class InFile : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("Settings that are not text.");
            if (options.Converters.Contains(ByName)) return reader.GetString()!;
            long length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
            if (length < Large / 3 * 4L) return Named(reader.GetString()!);
            // Not from the pool, which would keep it.
            byte[] text = GC.AllocateUninitializedArray<byte>(checked((int)length));
            int read = reader.CopyString(text);
            return Base64.DecodeFromUtf8InPlace(text.AsSpan(0, read), out int bytes) == OperationStatus.Done ? Keep(text.AsSpan(0, bytes)) : reader.GetString()!;
        }

        // A name in a file belongs to nothing.
        private static string Named(string text) => IsKept(text) ? throw new JsonException("Settings that are not there.") : text;

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (!IsKept(value) || options.Converters.Contains(ByName)) { writer.WriteStringValue(value); return; }
            using var from = Open(value);
            byte[] piece = ArrayPool<byte>.Shared.Rent(Piece);
            try
            {
                for (long left = from.Length; left > 0;)
                {
                    int now = (int)Math.Min(left, Piece);
                    from.ReadExactly(piece, 0, now);
                    left -= now;
                    writer.WriteBase64StringSegment(piece.AsSpan(0, now), isFinalSegment: left == 0);
                    writer.Flush();         // to the file, piece by piece
                }
            }
            finally { ArrayPool<byte>.Shared.Return(piece); }
        }
    }
}
