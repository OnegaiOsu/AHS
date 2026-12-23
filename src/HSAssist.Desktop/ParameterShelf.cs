using Avalonia.Threading;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The plug-in parameters the app has read from the plug-in host, by lane and device: the unfolded device cards and the
/// automation choosers show them. It also keeps what an unfolded card looks like (its search, what was touched), since the
/// device view is built anew after every change of the chain. On the UI thread.
/// </summary>
public sealed class ParameterShelf
{
    /// <summary>One device's parameters, and how its card shows them.</summary>
    public sealed class Shelf
    {
        private bool _open;
        /// <summary>The card is unfolded. Folding it forgets which rows were kept.</summary>
        public bool Open { get => _open; set { _open = value; if (!value) Forget(); } }
        /// <summary>Every parameter, not only the changed and automated ones.</summary>
        public bool All { get; set; }
        public string Search { get; set; } = "";
        public double Offset { get; set; }
        /// <summary>Listed since the card was unfolded, in the order they came (<see cref="AutomationMenu.Listed"/>).</summary>
        public List<uint> Kept { get; } = [];
        /// <summary>The card's columns so far: it grows with its rows and does not shrink under the mouse.</summary>
        public int Columns { get; set; } = 1;
        public List<ParameterInfo>? List { get; internal set; }
        public int Latency { get; internal set; }
        public bool Live { get; internal set; }
        public string? Error { get; internal set; }
        public bool Loading { get; internal set; }
        internal int Asked;

        public ParameterInfo? Find(uint id) => List?.FirstOrDefault(x => x.Id == id);
        internal void Touch(uint id) { if (Open && !Kept.Contains(id)) Kept.Add(id); }
        internal void Forget() { Kept.Clear(); Columns = 1; Offset = 0; }
        internal void Put(uint id, double value, string? display)
        {
            if (List?.FindIndex(x => x.Id == id) is not (>= 0 and var at)) return;
            List[at] = List[at] with { Value = value, Display = display ?? $"{value * 100:0} %" };
        }
    }

    private readonly Studio _studio;
    private readonly Dictionary<string, Shelf> _shelves = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A plug-in's controls by its class: the same on every lane, for the choosers.</summary>
    private readonly Dictionary<string, List<ParameterInfo>> _byClass = new(StringComparer.OrdinalIgnoreCase);

    public ParameterShelf(Studio studio)
    {
        _studio = studio;
        studio.Plugins.KnobMoved += (project, move) => Dispatcher.UIThread.Post(() => { if (_studio.Project?.OutDir == project) Moved(move); });
        studio.Plugins.KnobsSet += (project, set) => Dispatcher.UIThread.Post(() => { if (_studio.Project?.OutDir == project) Reread(set.Lane, set.Device); });
        // A project opened again starts with its changed parameters alone.
        studio.Opened += _ => { foreach (var shelf in _shelves.Values) shelf.Forget(); };
    }

    /// <summary>A plug-in changed several of its values by itself: read them again where they are shown.</summary>
    private void Reread(string lane, string device)
    {
        if (Of(lane, device).List is not null && _studio.Project is { } p && ChainEndpoints.Find(Chains.Read(p).Of(lane), device) is { } d) Load(lane, d, again: true);
    }

    /// <summary>A device's parameters (or one's value) are new: lane, device.</summary>
    public event Action<string, string>? Changed;

    private string KeyOf(string lane, string device) => $"{_studio.Project?.OutDir}|{lane}|{device}";
    public Shelf Of(string lane, string device) => _shelves.TryGetValue(KeyOf(lane, device), out var shelf) ? shelf : _shelves[KeyOf(lane, device)] = new Shelf();

    private static string ClassOf(ChainDevice d) => $"{d.Path}|{d.ClassId}";
    /// <summary>A plug-in's controls if any device of its kind was read (names and ids; the values may be another's).</summary>
    public IReadOnlyList<ParameterInfo>? Known(ChainDevice d) => _byClass.GetValueOrDefault(ClassOf(d));

    /// <summary>Reads a plug-in's parameters off the UI thread, once unless <paramref name="again"/>.</summary>
    public void Load(string lane, ChainDevice d, bool again = false, Action? then = null)
    {
        if (LaneChain.IsNative(d)) return;
        var shelf = Of(lane, d.Id);
        if (!again && (shelf.Loading || shelf.List is not null || shelf.Error is not null)) return;
        _ = Ask(shelf, lane, d, null, then);
    }

    /// <summary>Sets a parameter (0..1) by hand: heard live, kept in the device's settings.</summary>
    public Task Set(string lane, ChainDevice d, uint id, double value)
    {
        var shelf = Of(lane, d.Id);
        shelf.Touch(id);
        shelf.Put(id, value, null);
        return Ask(shelf, lane, d, new() { [id] = value }, _studio.Changed);
    }

    private async Task Ask(Shelf shelf, string lane, ChainDevice d, Dictionary<uint, double>? values, Action? then)
    {
        if (_studio.Project is not { } p) return;
        int asked = ++shelf.Asked;
        shelf.Loading = true;
        DeviceParametersResult? result = null;
        string? error = null;
        // The engine is made ready first when they are only read: their plug-in then is the one that plays.
        try { result = await Task.Run(() => Chains.Parameters(p, _studio.Plugins, values is null ? _studio.Engine : null, lane, d.Id, values)); }
        catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException or IOException or TimeoutException) { error = e.Message; }
        if (_studio.Project != p) return;
        if (error is not null) _studio.Say(error);
        // A newer question's answer counts, not an older one's that comes in late.
        if (asked == shelf.Asked)
        {
            shelf.Loading = false;
            shelf.Error = error;
            if (result is not null)
            {
                shelf.List = result.Parameters;
                (shelf.Latency, shelf.Live) = (result.LatencySamples, result.Live);
                _byClass[ClassOf(d)] = [.. result.Parameters];
            }
            Changed?.Invoke(lane, d.Id);
        }
        if (error is null) then?.Invoke();
    }

    /// <summary>A knob turned in a plug-in's window: its row follows, and is among the touched ones.</summary>
    private void Moved(KnobMove move)
    {
        var shelf = Of(move.Lane, move.Device);
        if (move.ByHand && move.Began) shelf.Touch(move.Parameter);
        if (shelf.List is null) return;
        if (move.Points.Count > 0) shelf.Put(move.Parameter, move.Points[^1].Value, null);
        Changed?.Invoke(move.Lane, move.Device);
        // Let go: the plug-in's own text for where it stands.
        if (move.Ended && shelf.Open) Reread(move.Lane, move.Device);
    }
}
