namespace NAudio.Vst3.Interop;

/// <summary>
/// Routing info (<c>Vst::RoutingInfo</c>) — describes how an event input channel maps to an audio
/// output bus for plug-ins with multiple busses.
/// </summary>
internal struct RoutingInfo
{
	public MediaType MediaType;

	public int BusIndex;

	/// <summary>Channel index, or <c>-1</c> for all channels.</summary>
	public int Channel;
}
