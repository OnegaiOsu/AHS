namespace NAudio.Vst3.Interop;

/// <summary>
/// I/O mode (<c>Vst::IoModes</c>) — used only for instrument plug-ins.
/// </summary>
internal enum IoMode
{
	Simple,
	Advanced,
	OfflineProcessing
}
