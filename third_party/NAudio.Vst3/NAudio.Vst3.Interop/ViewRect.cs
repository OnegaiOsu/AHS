namespace NAudio.Vst3.Interop;

/// <summary>
/// Plug-in view rectangle (<c>Steinberg::ViewRect</c>).
/// </summary>
internal struct ViewRect
{
	public int Left;

	public int Top;

	public int Right;

	public int Bottom;

	public int Width => Right - Left;

	public int Height => Bottom - Top;
}
