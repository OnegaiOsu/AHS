namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 media-type discriminator (<c>Vst::MediaTypes</c>). Values used by
/// <c>IComponent::getBusCount</c>, <c>IComponent::getBusInfo</c>, and <c>RoutingInfo</c>.
/// </summary>
internal enum MediaType
{
	/// <summary>Audio bus.</summary>
	Audio,
	/// <summary>Event (note/MIDI) bus.</summary>
	Event
}
