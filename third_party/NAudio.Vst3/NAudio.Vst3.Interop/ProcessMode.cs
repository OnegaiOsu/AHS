namespace NAudio.Vst3.Interop;

/// <summary>
/// Processing mode (<c>Vst::ProcessModes</c>) — realtime, prefetch, or offline.
/// </summary>
internal enum ProcessMode
{
	Realtime,
	Prefetch,
	Offline
}
