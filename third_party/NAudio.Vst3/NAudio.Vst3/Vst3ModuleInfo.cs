namespace NAudio.Vst3;

/// <summary>
/// A VST 3 module discovered on disk but not yet loaded. Cheap to enumerate; call
/// <see cref="M:NAudio.Vst3.Vst3Module.Load(System.String)" /> with <see cref="P:NAudio.Vst3.Vst3ModuleInfo.Path" /> to actually open the module.
/// </summary>
/// <param name="Path">Absolute path to the <c>.vst3</c> entry (either a bundle folder or a flat
/// DLL — both shapes are accepted by <see cref="M:NAudio.Vst3.Vst3Module.Load(System.String)" />).</param>
/// <param name="Name">Display name (file name without the <c>.vst3</c> extension).</param>
public sealed record Vst3ModuleInfo(string Path, string Name);
