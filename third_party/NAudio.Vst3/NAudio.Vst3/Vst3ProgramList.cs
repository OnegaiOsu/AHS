using System.Collections.Generic;

namespace NAudio.Vst3;

/// <summary>
/// A VST 3® program list — a named set of programs (presets) the plug-in ships, enumerated from its
/// <c>IUnitInfo</c>. Surfaced via <see cref="P:NAudio.Vst3.Vst3Plugin.ProgramLists" /> and
/// <see cref="P:NAudio.Vst3.Vst3Plugin.ActiveProgramList" />.
/// </summary>
/// <remarks>
/// To switch to a program by index, drive the plug-in's program-change parameter with
/// <see cref="M:NAudio.Vst3.Vst3Plugin.SendProgramChange(System.Int32,System.Int64)" /> (live) or <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueProgramChange(System.Int32)" />
/// (segment-driven) — VST 3 has no program-change <i>event</i>; selection is a parameter change.
/// </remarks>
public sealed class Vst3ProgramList
{
	/// <summary>The program-list identifier (<c>ProgramListID</c>).</summary>
	public int Id { get; }

	/// <summary>The program-list name (e.g. <c>"Factory"</c>); may be empty.</summary>
	public string Name { get; }

	/// <summary>The program names, indexed by program number (0-based).</summary>
	public IReadOnlyList<string> Programs { get; }

	internal Vst3ProgramList(int id, string name, IReadOnlyList<string> programs)
	{
		Id = id;
		Name = name;
		Programs = programs;
	}

	/// <inheritdoc />
	public override string ToString()
	{
		return $"{Name} ({Programs.Count} programs)";
	}
}
