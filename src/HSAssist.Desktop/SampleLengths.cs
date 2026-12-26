using System.Collections.Concurrent;
using Avalonia.Threading;
using HSAssist.Core.Audio;

namespace HSAssist.Desktop;

/// <summary>
/// The lengths the browser shows beside its samples. A row asks when it comes on screen; the headers are read off the UI
/// thread, the row asked for last first, and rows that scrolled away meanwhile are skipped.
/// </summary>
internal sealed class SampleLengths(Studio studio)
{
    private readonly ConcurrentDictionary<string, string> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentStack<(string Path, Func<bool> Wanted, Action<string> Show)> _asked = new();
    private int _reading;

    /// <summary>How many files were looked into (the checks).</summary>
    internal int Read { get; private set; }

    /// <summary>The length as text, if it is known already; else <paramref name="show"/> gets it on the UI thread once it is.</summary>
    /// <param name="path">The sample.</param>
    /// <param name="wanted">Whether its row is still on screen (asked on any thread).</param>
    /// <param name="show">Puts it into the row.</param>
    public string? Ask(string path, Func<bool> wanted, Action<string> show)
    {
        if (_known.TryGetValue(path, out string? text)) return text;
        _asked.Push((path, wanted, show));
        if (Interlocked.Exchange(ref _reading, 1) == 0) studio.Background(Work);
        return null;
    }

    /// <summary>The files may have been written again.</summary>
    public void Forget(string folder)
    {
        foreach (string path in _known.Keys.Where(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase))) _known.TryRemove(path, out _);
    }

    private void Work()
    {
        do
        {
            while (_asked.TryPop(out var ask))
            {
                if (!ask.Wanted()) continue;
                if (!_known.TryGetValue(ask.Path, out string? text))
                {
                    Read++;
                    _known[ask.Path] = text = SoundHeader.Of(ask.Path) is { } header ? SoundHeader.Text(header.Seconds) : "";
                }
                Dispatcher.UIThread.Post(() => ask.Show(text), DispatcherPriority.Background);
            }
            Volatile.Write(ref _reading, 0);
            // One may have been asked for between the last look and the line above.
        } while (!_asked.IsEmpty && Interlocked.Exchange(ref _reading, 1) == 0);
    }
}
