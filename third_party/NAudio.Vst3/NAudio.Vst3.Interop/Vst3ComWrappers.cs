using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Shared <see cref="T:System.Runtime.InteropServices.Marshalling.StrategyBasedComWrappers" /> instance for projecting VST 3 native pointers
/// onto <c>[GeneratedComInterface]</c> wrappers and exposing managed CCWs back to the plug-in.
/// </summary>
/// <remarks>
/// Re-using one instance across the library matches the NAudio.Wasapi pattern and keeps the
/// internal wrapper cache coherent for a given native object identity.
/// </remarks>
internal static class Vst3ComWrappers
{
	public static StrategyBasedComWrappers Instance { get; } = new StrategyBasedComWrappers();
}
