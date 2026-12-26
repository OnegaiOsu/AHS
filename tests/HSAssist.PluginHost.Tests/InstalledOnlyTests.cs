using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

/// <summary>The host loads the installed plug-ins and no other file, whatever it is asked for.</summary>
[Collection("NativeSeams")]
public sealed class InstalledOnlyTests : IDisposable
{
    private readonly Rig _rig = new();
    public void Dispose() => _rig.Dispose();

    private string Strange => _rig.File("unlisted");

    private void Refused(string op, object args)
    {
        var e = Assert.ThrowsAny<Exception>(() => _rig.Get(op, args));
        Assert.Contains("not one of the plug-ins installed", e.Message);
        Assert.Empty(StandIn.Log);
    }

    [Fact]
    public void Loading_it_is_refused() => Refused(Ops.Load, new LoadArgs(Strange, StandIn.ClassId, 44100, 512));

    [Fact]
    public void So_is_its_window() => Refused(Ops.OpenEditor, new OpenEditorArgs("key/a", Strange, StandIn.ClassId, "", "a", 0));

    [Fact]
    public void So_are_its_parameters() => Refused(Ops.DeviceParameters, new DeviceParametersArgs(Strange, StandIn.ClassId, "", "key/a"));

    [Fact]
    public void So_are_its_presets()
    {
        string file = Path.Combine(Path.GetTempPath(), "strange.vstpreset");
        Refused(Ops.SavePreset, new PresetArgs(Strange, StandIn.ClassId, "", file));
        Refused(Ops.LoadPreset, new PresetArgs(Strange, StandIn.ClassId, "", file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void So_is_a_sound_through_it()
    {
        string file = Path.Combine(Path.GetTempPath(), "strange.wav");
        Refused(Ops.RenderNote, new RenderNoteArgs(new RenderDevice(Strange, StandIn.ClassId, ""), 60, 0.8, 0.1, file, new RenderRules()));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Playback_leaves_it_out_and_plays_the_others()
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        Rig.Done(_rig.Load(_rig.Device("unlisted"), _rig.Device("b")), "the arrangement");
        Assert.Contains("file b", StandIn.Log);
        Assert.DoesNotContain("file unlisted", StandIn.Log);
    }
}
