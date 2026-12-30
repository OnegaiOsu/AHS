using HSAssist.Core.Automation;

namespace HSAssist.Server.Playback;

/// <summary>
/// The Main track (as in Live): one fader, one device chain and one automation lane over every lane.
/// Its chain is stored under the lane id "main" in chains.json and its curves under "main" in
/// automation.json. Live playback runs its devices once, on every lane and group summed (as in a DAW),
/// and the osu! export renders every sound through them after its track's and its group's devices.
/// </summary>
public static class MainTrack
{
    public const string Id = "main";

    /// <summary>A lane's automation values with Main's on top: volumes multiply, pans and pitches add, up to their limits (a sound four octaves down would be 16 times as long).</summary>
    public static AutomationValues Combine(AutomationValues lane, AutomationValues main) =>
        new(lane.Volume * main.Volume / 100, Math.Clamp(lane.Pan + main.Pan, -1, 1), AutomationFile.Quantise(lane.Pitch + main.Pitch, 0, AutomationParameter.Pitch));
}
