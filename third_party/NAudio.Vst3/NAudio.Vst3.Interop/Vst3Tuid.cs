using System;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Helpers for the 16-byte raw <c>TUID</c> values that VST 3 uses for class and interface
/// identifiers (the <c>Steinberg::TUID</c> typedef = <c>char[16]</c>).
/// </summary>
internal static class Vst3Tuid
{
	/// <summary>
	/// Formats a 16-byte TUID as a 32-character hexadecimal string. Matches the encoding used
	/// by <see cref="P:NAudio.Vst3.Vst3ClassInfo.ClassId" />.
	/// </summary>
	public unsafe static string Format(byte* tuid)
	{
		return Convert.ToHexString(new ReadOnlySpan<byte>(tuid, 16));
	}

	/// <summary>
	/// Parses a 32-character hex TUID (as produced by <see cref="M:NAudio.Vst3.Interop.Vst3Tuid.Format(System.Byte*)" />) back into a
	/// 16-byte raw buffer.
	/// </summary>
	public static void Parse(string hexClassId, Span<byte> dest)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(hexClassId, "hexClassId");
		if (hexClassId.Length != 32)
		{
			throw new ArgumentException($"Class ID must be 32 hex characters; got {hexClassId.Length}", "hexClassId");
		}
		if (dest.Length < 16)
		{
			throw new ArgumentException("Destination buffer must be at least 16 bytes.", "dest");
		}
		Convert.FromHexString(hexClassId, dest, out var _, out var _);
	}
}
