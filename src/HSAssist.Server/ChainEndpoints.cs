using HSAssist.Core.Audio;
using HSAssist.Osu;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// Each lane's plug-in chain (chains.json in the project folder), the routes that change it, and
/// the offline render the export uses: the lane's sample through its active devices, in the
/// plug-in host.
/// </summary>
public static class ChainEndpoints
{
    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, ChainFile.DefaultName);
    public static ChainFile Load(ProjectSession p) => ChainFile.Load(PathOf(p));
    public static RenderRules Rules() => new(CapSeconds: AppSettings.Load().TailCapSeconds);
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The chain as a function the bouncer calls once per distinct sound: the audio goes to the host
    /// as a float WAV, comes back rendered, and what the render reports (clipping, a tail cut at the
    /// cap) becomes an export warning.
    /// </summary>
    public static Func<AudioBuffer, AudioBuffer> Renderer(PluginService plugins, string lane, LaneChain chain, RenderRules rules,
                                                          string folder, List<ApplyWarning> notes)
    {
        var devices = chain.Active.Select(d => new RenderDevice(d.Path, d.ClassId, d.State)).ToList();
        string names = string.Join(" → ", chain.Active.Select(d => d.Name));
        return audio =>
        {
            Directory.CreateDirectory(folder);
            string id = Guid.NewGuid().ToString("N")[..12];
            string input = Path.Combine(folder, $"in-{id}.wav"), output = Path.Combine(folder, $"out-{id}.wav");
            try
            {
                AudioFile.WriteWav(input, audio);
                var result = plugins.Host.CallAsync<RenderResult>(Ops.Render, new RenderArgs(devices, input, output, rules), RenderTimeout)
                    .GetAwaiter().GetResult();
                if (result.PeakDb > 0)
                    notes.Add(new("plugin-clip", $"{lane}: {names} peaks at +{result.PeakDb:0.0} dBFS; the exported file is clipped there. Turn its output down."));
                if (result.TailCapped)
                    notes.Add(new("plugin-tail", $"{lane}: {names} still rings after {rules.CapSeconds:0.##} s; the tail is cut at the cap (Settings)."));
                return AudioFile.Read(output);
            }
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
            {
                throw new InvalidOperationException($"{lane}: rendering through {names} failed: {e.Message}", e);
            }
            finally
            {
                File.Delete(input);
                File.Delete(output);
            }
        };
    }

    private static object View(ChainFile chains) => new
    {
        lanes = chains.Lanes.ToDictionary(kv => kv.Key, kv => kv.Value.Devices.Select(d => new
        {
            d.Id, d.Path, d.ClassId, d.Name, d.Vendor, d.Bypass, stateBytes = (d.State.Length * 3) / 4,
        })),
    };

    private static readonly object Gate = new();

    private static IResult Change(ProjectSession p, string lane, Func<List<ChainDevice>, List<ChainDevice>> change)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var next = change([.. chains.Of(lane).Devices]);
            if (next.Count == 0) chains.Lanes.Remove(lane);
            else chains.Lanes[lane] = new LaneChain(next);
            chains.Save(PathOf(p));
            return Results.Json(View(chains));
        }
    }

    public static void MapChains(this RouteGroupBuilder api)
    {
        api.MapGet("/chains", (AppState s) => s.Session is { } p ? Results.Json(View(Load(p))) : Results.NotFound());

        // Adds a plug-in at the end of the lane's chain (or at index), with its default state.
        api.MapPost("/chains/{lane}/devices", async (AppState s, PluginService plugins, string lane, AddDevice request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            try
            {
                var host = plugins.Host;
                var loaded = await host.CallAsync<LoadResult>(Ops.Load, new LoadArgs(request.Path, request.ClassId, 44100, 512), TimeSpan.FromSeconds(30));
                try
                {
                    if (loaded.IsInstrument) return Results.BadRequest(new { error = $"{loaded.Name} is an instrument; a lane's chain takes effects for now." });
                    var state = await host.CallAsync<StateBlob>(Ops.GetState, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10));
                    var device = new ChainDevice(Guid.NewGuid().ToString("N")[..8], request.Path, request.ClassId, loaded.Name, loaded.Vendor, state.State);
                    return Change(p, lane, list => { list.Insert(Math.Clamp(request.Index ?? list.Count, 0, list.Count), device); return list; });
                }
                finally
                {
                    await host.CallAsync(Ops.Unload, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or FileNotFoundException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        api.MapPut("/chains/{lane}/devices/{id}", (AppState s, string lane, string id, DeviceChange request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            return Change(p, lane, list =>
            {
                int at = list.FindIndex(d => d.Id == id);
                if (at < 0) return list;
                var device = list[at] with { Bypass = request.Bypass ?? list[at].Bypass };
                list.RemoveAt(at);
                list.Insert(Math.Clamp(request.Index ?? at, 0, list.Count), device);
                return list;
            });
        });

        api.MapDelete("/chains/{lane}/devices/{id}", (AppState s, string lane, string id) =>
            s.Session is { } p ? Change(p, lane, list => { list.RemoveAll(d => d.Id == id); return list; }) : Results.NotFound());
    }

    public sealed record AddDevice(string Path, string ClassId, int? Index);
    public sealed record DeviceChange(bool? Bypass, int? Index);
}
