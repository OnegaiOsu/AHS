using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NAudio.Vst3;

/// <summary>
/// Reads and writes Steinberg <c>.vstpreset</c> files — the standard on-disk container for a
/// VST 3 plug-in's saved state. A preset bundles the component (DSP) state blob and, optionally,
/// the controller (UI / parameter) state blob, tagged with the plug-in's class identifier so a
/// host can refuse to load a preset that belongs to a different plug-in.
/// </summary>
/// <remarks>
/// <para>
/// This type handles only the binary container. To save or load the state of a <i>live</i> plug-in
/// use <see cref="M:NAudio.Vst3.Vst3Plugin.SavePreset(System.String)" /> / <see cref="M:NAudio.Vst3.Vst3Plugin.LoadPreset(System.String)" />,
/// which capture and apply the component / controller blobs for you.
/// </para>
/// <para>
/// File layout (all integers little-endian, offsets relative to the start of the preset):
/// </para>
/// <code>
/// Header (48 bytes):  "VST3" | int32 version | char[32] classID | int64 chunkListOffset
/// Chunk data:         &lt;component bytes&gt;&lt;controller bytes&gt;&lt;meta-info bytes&gt;
/// Chunk list:         "List" | int32 entryCount | { char[4] id, int64 offset, int64 size } * n
/// </code>
/// <para>
/// The class ID stored in the header is the COM / GUID string form Steinberg uses on Windows
/// (<c>COM_COMPATIBLE</c>): the 16-byte <c>TUID</c> rendered as a 32-character hex string with the
/// first three GUID fields byte-swapped. The <see cref="P:NAudio.Vst3.Vst3PresetContents.ClassId" /> returned by
/// <see cref="M:NAudio.Vst3.Vst3Preset.Read(System.IO.Stream)" /> is converted back to the raw-TUID hex used elsewhere in the library
/// (e.g. <see cref="P:NAudio.Vst3.Vst3ClassInfo.ClassId" />), so the two are directly comparable.
/// </para>
/// </remarks>
public static class Vst3Preset
{
	/// <summary>Chunk id for the component (processor / DSP) state blob.</summary>
	public const string ComponentChunkId = "Comp";

	/// <summary>Chunk id for the controller (edit-controller / parameter) state blob.</summary>
	public const string ControllerChunkId = "Cont";

	/// <summary>Chunk id for the optional XML meta-info chunk.</summary>
	public const string MetaInfoChunkId = "Info";

	private const int FormatVersion = 1;

	private const int ClassIdSize = 32;

	private static ReadOnlySpan<byte> HeaderMagic => "VST3"u8;

	private static ReadOnlySpan<byte> ListMagic => "List"u8;

	/// <summary>
	/// Writes a <c>.vstpreset</c> to <paramref name="stream" /> (which must be seekable). The
	/// component blob is always written; the controller blob is written only when
	/// <paramref name="controllerState" /> is non-empty, and the meta-info chunk only when
	/// <paramref name="metaInfoXml" /> is non-null.
	/// </summary>
	/// <param name="stream">Destination stream; written from its current position and must be seekable.</param>
	/// <param name="classId">
	/// The plug-in's class id as 32 hex characters in raw-TUID order (i.e. the value of
	/// <see cref="P:NAudio.Vst3.Vst3ClassInfo.ClassId" /> / <see cref="P:NAudio.Vst3.Vst3Plugin.ClassInfo" />). It is converted to
	/// the GUID string form on the wire.
	/// </param>
	/// <param name="componentState">The component (DSP) state blob.</param>
	/// <param name="controllerState">The controller state blob, or empty to omit the chunk.</param>
	/// <param name="metaInfoXml">Optional meta-info XML, or null to omit the chunk.</param>
	public static void Write(Stream stream, string classId, ReadOnlySpan<byte> componentState, ReadOnlySpan<byte> controllerState, string? metaInfoXml = null)
	{
		ArgumentNullException.ThrowIfNull(stream, "stream");
		ArgumentNullException.ThrowIfNull(classId, "classId");
		if (!stream.CanSeek)
		{
			throw new ArgumentException("Stream must be seekable to write a .vstpreset.", "stream");
		}
		string s = TuidHexToPresetClassId(classId);
		long startPos = stream.Position;
		BinaryWriter writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
		List<(string Id, long Offset, long Size)> entries;
		try
		{
			writer.Write(HeaderMagic);
			writer.Write(1);
			writer.Write(Encoding.ASCII.GetBytes(s));
			long position = stream.Position;
			writer.Write(0L);
			entries = new List<(string, long, long)>(3);
			WriteChunk("Comp", componentState);
			if (!controllerState.IsEmpty)
			{
				WriteChunk("Cont", controllerState);
			}
			if (!string.IsNullOrEmpty(metaInfoXml))
			{
				WriteChunk("Info", Encoding.UTF8.GetBytes(metaInfoXml));
			}
			long value = stream.Position - startPos;
			writer.Write(ListMagic);
			writer.Write(entries.Count);
			foreach (var (s2, value2, value3) in entries)
			{
				writer.Write(Encoding.ASCII.GetBytes(s2));
				writer.Write(value2);
				writer.Write(value3);
			}
			writer.Flush();
			long position2 = stream.Position;
			stream.Position = position;
			writer.Write(value);
			writer.Flush();
			stream.Position = position2;
		}
		finally
		{
			if (writer != null)
			{
				((IDisposable)writer).Dispose();
			}
		}
		void WriteChunk(string id, ReadOnlySpan<byte> data)
		{
			long item = stream.Position - startPos;
			writer.Write(data);
			entries.Add((id, item, data.Length));
		}
	}

	/// <summary>Reads and parses a <c>.vstpreset</c> from the given file.</summary>
	public static Vst3PresetContents Read(string filePath)
	{
		ArgumentException.ThrowIfNullOrEmpty(filePath, "filePath");
		using FileStream stream = File.OpenRead(filePath);
		return Read(stream);
	}

	/// <summary>
	/// Reads and parses a <c>.vstpreset</c> from <paramref name="stream" /> (which must be seekable).
	/// </summary>
	/// <exception cref="T:System.IO.InvalidDataException">The stream is not a well-formed <c>.vstpreset</c>.</exception>
	public static Vst3PresetContents Read(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream, "stream");
		if (!stream.CanSeek)
		{
			throw new ArgumentException("Stream must be seekable to read a .vstpreset.", "stream");
		}
		try
		{
			return ReadCore(stream);
		}
		catch (EndOfStreamException innerException)
		{
			throw new InvalidDataException("Truncated .vstpreset.", innerException);
		}
	}

	private static Vst3PresetContents ReadCore(Stream stream)
	{
		long position = stream.Position;
		using BinaryReader binaryReader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
		string presetClassId = ReadHeaderClassString(binaryReader, out var version, out var listOffset);
		stream.Position = position + listOffset;
		Span<byte> span = stackalloc byte[4];
		if (binaryReader.Read(span) != 4 || !span.SequenceEqual(ListMagic))
		{
			throw new InvalidDataException("Malformed .vstpreset (missing 'List' chunk list).");
		}
		int num = binaryReader.ReadInt32();
		if (num < 0 || num > 1024)
		{
			throw new InvalidDataException($"Implausible .vstpreset chunk count ({num}).");
		}
		byte[] array = null;
		byte[] controllerState = null;
		string metaInfoXml = null;
		for (int i = 0; i < num; i++)
		{
			string text = Encoding.ASCII.GetString(binaryReader.ReadBytes(4));
			long num2 = binaryReader.ReadInt64();
			long num3 = binaryReader.ReadInt64();
			long num4 = stream.Length - position;
			if (num2 < 0 || num3 < 0 || num3 > int.MaxValue || num2 > num4 || num3 > num4 - num2)
			{
				throw new InvalidDataException("Truncated .vstpreset (chunk '" + text + "' out of range).");
			}
			long position2 = stream.Position;
			stream.Position = position + num2;
			byte[] array2 = binaryReader.ReadBytes((int)num3);
			stream.Position = position2;
			switch (text)
			{
			case "Comp":
				array = array2;
				break;
			case "Cont":
				controllerState = array2;
				break;
			case "Info":
				metaInfoXml = Encoding.UTF8.GetString(array2);
				break;
			}
		}
		if (array == null)
		{
			throw new InvalidDataException("Preset has no component ('Comp') chunk.");
		}
		return new Vst3PresetContents(PresetClassIdToTuidHex(presetClassId), array, controllerState, metaInfoXml, version);
	}

	/// <summary>Reads just the class id from a <c>.vstpreset</c> file, without loading the state blobs.</summary>
	public static string ReadClassId(string filePath)
	{
		ArgumentException.ThrowIfNullOrEmpty(filePath, "filePath");
		using FileStream stream = File.OpenRead(filePath);
		return ReadClassId(stream);
	}

	/// <summary>
	/// Reads just the class id from a <c>.vstpreset</c> stream, without loading the state blobs.
	/// Returned in raw-TUID hex so it can be compared directly with <see cref="P:NAudio.Vst3.Vst3ClassInfo.ClassId" />.
	/// </summary>
	public static string ReadClassId(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream, "stream");
		try
		{
			using BinaryReader reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
			int version;
			long listOffset;
			return PresetClassIdToTuidHex(ReadHeaderClassString(reader, out version, out listOffset));
		}
		catch (EndOfStreamException innerException)
		{
			throw new InvalidDataException("Truncated .vstpreset.", innerException);
		}
	}

	private static string ReadHeaderClassString(BinaryReader reader, out int version, out long listOffset)
	{
		Span<byte> span = stackalloc byte[4];
		if (reader.Read(span) != 4 || !span.SequenceEqual(HeaderMagic))
		{
			throw new InvalidDataException("Not a .vstpreset file (missing 'VST3' header).");
		}
		version = reader.ReadInt32();
		byte[] array = reader.ReadBytes(32);
		if (array.Length < 32)
		{
			throw new InvalidDataException("Truncated .vstpreset header.");
		}
		listOffset = reader.ReadInt64();
		return Encoding.ASCII.GetString(array);
	}

	internal static string TuidHexToPresetClassId(string tuidHex)
	{
		if (tuidHex == null || tuidHex.Length != 32)
		{
			throw new ArgumentException($"Class id must be {32} hex characters.", "tuidHex");
		}
		Span<byte> span = stackalloc byte[16];
		if (Convert.FromHexString(tuidHex, span, out var _, out var bytesWritten) != OperationStatus.Done || bytesWritten != 16)
		{
			throw new ArgumentException("Class id is not valid hexadecimal.", "tuidHex");
		}
		return new Guid(span).ToString("N").ToUpperInvariant();
	}

	private static string PresetClassIdToTuidHex(string presetClassId)
	{
		if (!Guid.TryParseExact(presetClassId.Trim().TrimEnd('\0'), "N", out var result))
		{
			throw new InvalidDataException("Preset class id '" + presetClassId + "' is not a valid VST 3 class identifier.");
		}
		return Convert.ToHexString(result.ToByteArray());
	}
}
