namespace NAudio.Vst3.Interop;

/// <summary>
/// Platform-UI type identifiers (UTF-8 C strings) used with <c>IPlugView::attached</c>.
/// </summary>
/// <remarks>
/// The string passed to the plug-in is null-terminated ASCII / UTF-8. <see cref="F:NAudio.Vst3.Interop.PlatformUITypes.Hwnd" /> is the
/// Windows variant; the others are listed for future macOS / iOS / Linux / Wayland support.
/// </remarks>
internal static class PlatformUITypes
{
	public const string Hwnd = "HWND";

	public const string HiView = "HIView";

	public const string NSView = "NSView";

	public const string UIView = "UIView";

	public const string X11EmbedWindowId = "X11EmbedWindowID";

	public const string WaylandSurfaceId = "WaylandSurfaceID";
}
