using System.Runtime.InteropServices;
using static AHS.Core.Audio.LibSndFile;

namespace AHS.Core.Audio;

/// <summary>
/// Writes 24-bit FLAC with libsndfile, as <see cref="PackedSound"/> does (Windows' own encoder can end the whole program when
/// several files are written side by side). Separated stems often peak a little over full scale (drum stems up to +2 dB in
/// testing), which FLAC cannot hold, so audio that peaks over is turned down first and the factor that restores it is returned:
/// multiply what is read back by it. 24-bit keeps the error under 1e-7 (about -140 dB); a 216 s stereo stem is a third of its
/// 32-bit float WAV.
/// </summary>
public static class FlacWriter
{
    /// <returns>The gain to apply when reading the file back (1 when nothing was turned down).</returns>
    /// <exception cref="IOException">It could not be written whole. A file already at <paramref name="path"/> stays as it was.</exception>
    public static double Write(string path, AudioBuffer audio) => Write(path, audio, File.Create);

    /// <param name="create">Makes the file (another way in tests).</param>
    internal static double Write(string path, AudioBuffer audio, Func<string, Stream> create)
    {
        if (audio.ChannelCount > 2) audio = audio.ToStereo();
        float peak = 0;
        foreach (var channel in audio.Channels)
            foreach (float v in channel) peak = Math.Max(peak, Math.Abs(v));
        double restore = peak > 0.999f ? peak / 0.999 : 1;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".part.flac";
        try
        {
            using (var stream = create(temporary)) Encode(stream, audio, (float)(PackedSound.Full / restore), Path.GetFileName(path));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return restore;
    }

    /// <summary>Reads a FLAC written here and restores its level.</summary>
    public static AudioBuffer Read(string path, double gain)
    {
        var audio = AudioFile.Read(path);
        if (Math.Abs(gain - 1) > 1e-9)
            foreach (var channel in audio.Channels)
                for (int i = 0; i < channel.Length; i++) channel[i] = (float)(channel[i] * gain);
        return audio;
    }

    /// <summary>
    /// libsndfile writes through the stream: what goes wrong there is known by its own message (a full disk), also in the last
    /// piece and the header, which are only written when the file is closed.
    /// </summary>
    private static void Encode(Stream stream, AudioBuffer audio, float scale, string name)
    {
        Exception? wrong = null;
        long Do(Func<long> work, long failed)
        {
            if (wrong is not null) return failed;
            try { return work(); }
            catch (Exception e) { wrong = e; return failed; }          // never through native code
        }
        var calls = new Calls
        {
            Length = _ => Do(() => stream.Length, -1),
            Seek = (offset, from, _) => Do(() => stream.Seek(offset, (SeekOrigin)from), -1),
            Read = (to, count, _) => Do(() =>
            {
                var bytes = new byte[count];
                int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                Marshal.Copy(bytes, 0, to, read);
                return read;
            }, 0),
            Write = (from, count, _) => Do(() =>
            {
                var bytes = new byte[count];
                Marshal.Copy(from, bytes, 0, bytes.Length);
                stream.Write(bytes);
                return count;
            }, 0),
            Tell = _ => Do(() => stream.Position, -1),
        };
        var info = new Info { SampleRate = audio.SampleRate, Channels = audio.ChannelCount, Format = Flac24 };
        IntPtr file = sf_open_virtual(ref calls, Writing, ref info, IntPtr.Zero);
        string? why = file == IntPtr.Zero ? Error(IntPtr.Zero) : null;
        if (file != IntPtr.Zero)
        {
            int closed;
            try { PackedSound.Fill(file, audio, scale, name); }
            catch (IOException e) { wrong ??= e; }
            finally { closed = sf_close(file); }
            if (closed != 0) why = $"error {closed}";
        }
        GC.KeepAlive(calls);
        if (wrong is null && why is null) Do(() => { stream.Flush(); return 0; }, 0);
        if (wrong is not null) throw wrong is IOException or UnauthorizedAccessException ? wrong : new IOException($"Could not write {name}: {wrong.Message}", wrong);
        if (why is not null) throw new IOException($"Could not write {name}: {why}");
    }

    private delegate long LengthCall(IntPtr user);
    private delegate long SeekCall(long offset, int from, IntPtr user);
    private delegate long DataCall(IntPtr data, long count, IntPtr user);

    /// <summary>SF_VIRTUAL_IO.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Calls
    {
        public LengthCall Length;
        public SeekCall Seek;
        public DataCall Read, Write;
        public LengthCall Tell;
    }

    [DllImport("libsndfile_x64")] private static extern IntPtr sf_open_virtual(ref Calls calls, int mode, ref Info info, IntPtr user);
}
