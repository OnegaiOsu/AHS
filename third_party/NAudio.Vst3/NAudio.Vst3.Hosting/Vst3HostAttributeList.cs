using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side managed implementation of <see cref="T:NAudio.Vst3.Interop.IAttributeList" /> — a typed string-keyed
/// dictionary that JUCE-wrapped and Steinberg-SDK-helper plug-ins use as the on-wire container
/// for their parameter state. Returned from <see cref="M:NAudio.Vst3.Hosting.Vst3HostApplication.CreateInstance(System.IntPtr,System.IntPtr,System.IntPtr@)" />
/// when the plug-in asks for <c>IAttributeList::iid</c>.
/// </summary>
/// <remarks>
/// <para>
/// Per the SDK contract: <c>setBinary</c> copies the supplied bytes; the pointer returned from
/// <c>getBinary</c> is owned by the attribute list and remains valid until the same key is
/// overwritten or the list is released. We honour both rules by allocating native memory for
/// each binary value and freeing it when overwritten or on finalisation.
/// </para>
/// <para>
/// <c>AttrID</c> keys are <c>const char*</c> in the SDK; we decode them as UTF-8 (which covers
/// the ASCII identifiers JUCE and the SDK helpers use in practice).
/// </para>
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3HostAttributeList : IAttributeList
{
	private enum Kind
	{
		Int,
		Float,
		String,
		Binary
	}

	private readonly struct Value
	{
		public readonly Kind Kind;

		public readonly long IntValue;

		public readonly double FloatValue;

		public readonly string? StringValue;

		public readonly nint BinaryPointer;

		public readonly uint BinarySize;

		public Value(long v)
		{
			Kind = Kind.Int;
			IntValue = v;
			FloatValue = 0.0;
			StringValue = null;
			BinaryPointer = IntPtr.Zero;
			BinarySize = 0u;
		}

		public Value(double v)
		{
			Kind = Kind.Float;
			IntValue = 0L;
			FloatValue = v;
			StringValue = null;
			BinaryPointer = IntPtr.Zero;
			BinarySize = 0u;
		}

		public Value(string v)
		{
			Kind = Kind.String;
			IntValue = 0L;
			FloatValue = 0.0;
			StringValue = v;
			BinaryPointer = IntPtr.Zero;
			BinarySize = 0u;
		}

		public Value(nint ptr, uint size)
		{
			Kind = Kind.Binary;
			IntValue = 0L;
			FloatValue = 0.0;
			StringValue = null;
			BinaryPointer = ptr;
			BinarySize = size;
		}
	}

	private readonly Dictionary<string, Value> _values = new Dictionary<string, Value>(StringComparer.Ordinal);

	public int SetInt(nint id, long value)
	{
		if (!TryReadKey(id, out string key))
		{
			return -2147024809;
		}
		ReplaceValue(key, new Value(value));
		return 0;
	}

	public int GetInt(nint id, out long value)
	{
		value = 0L;
		if (!TryReadKey(id, out string key) || !_values.TryGetValue(key, out var value2) || value2.Kind != Kind.Int)
		{
			return 1;
		}
		value = value2.IntValue;
		return 0;
	}

	public int SetFloat(nint id, double value)
	{
		if (!TryReadKey(id, out string key))
		{
			return -2147024809;
		}
		ReplaceValue(key, new Value(value));
		return 0;
	}

	public int GetFloat(nint id, out double value)
	{
		value = 0.0;
		if (!TryReadKey(id, out string key) || !_values.TryGetValue(key, out var value2) || value2.Kind != Kind.Float)
		{
			return 1;
		}
		value = value2.FloatValue;
		return 0;
	}

	public int SetString(nint id, nint value)
	{
		if (!TryReadKey(id, out string key))
		{
			return -2147024809;
		}
		string v = ((value == IntPtr.Zero) ? string.Empty : (Marshal.PtrToStringUni(value) ?? string.Empty));
		ReplaceValue(key, new Value(v));
		return 0;
	}

	public unsafe int GetString(nint id, nint value, uint sizeInBytes)
	{
		if (!TryReadKey(id, out string key) || !_values.TryGetValue(key, out var value2) || value2.Kind != Kind.String)
		{
			return 1;
		}
		if (value == IntPtr.Zero || sizeInBytes < 2)
		{
			return -2147024809;
		}
		int num = (int)(sizeInBytes / 2);
		Span<char> destination = new Span<char>((void*)value, num);
		destination.Clear();
		ReadOnlySpan<char> readOnlySpan = value2.StringValue;
		readOnlySpan[..Math.Min(readOnlySpan.Length, num - 1)].CopyTo(destination);
		return 0;
	}

	public unsafe int SetBinary(nint id, nint data, uint sizeInBytes)
	{
		if (!TryReadKey(id, out string key))
		{
			return -2147024809;
		}
		nint num = IntPtr.Zero;
		if (sizeInBytes != 0)
		{
			num = (nint)NativeMemory.Alloc(sizeInBytes);
			if (data != IntPtr.Zero)
			{
				Buffer.MemoryCopy((void*)data, (void*)num, sizeInBytes, sizeInBytes);
			}
		}
		ReplaceValue(key, new Value(num, sizeInBytes));
		return 0;
	}

	public int GetBinary(nint id, out nint data, out uint sizeInBytes)
	{
		data = IntPtr.Zero;
		sizeInBytes = 0u;
		if (!TryReadKey(id, out string key) || !_values.TryGetValue(key, out var value) || value.Kind != Kind.Binary)
		{
			return 1;
		}
		data = value.BinaryPointer;
		sizeInBytes = value.BinarySize;
		return 0;
	}

	private unsafe void ReplaceValue(string key, Value newValue)
	{
		if (_values.TryGetValue(key, out var value) && value.Kind == Kind.Binary && value.BinaryPointer != IntPtr.Zero)
		{
			NativeMemory.Free((void*)value.BinaryPointer);
		}
		_values[key] = newValue;
	}

	private unsafe static bool TryReadKey(nint ptr, out string key)
	{
		if (ptr == IntPtr.Zero)
		{
			key = string.Empty;
			return false;
		}
		ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)ptr);
		key = Encoding.UTF8.GetString(bytes);
		return true;
	}

	unsafe ~Vst3HostAttributeList()
	{
		foreach (Value value in _values.Values)
		{
			if (value.Kind == Kind.Binary && value.BinaryPointer != IntPtr.Zero)
			{
				NativeMemory.Free((void*)value.BinaryPointer);
			}
		}
		_values.Clear();
	}
}
