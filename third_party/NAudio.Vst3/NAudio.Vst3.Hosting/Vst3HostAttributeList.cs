using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// The host's <see cref="IAttributeList" />: values by name, which a plug-in fills and reads.
/// </summary>
/// <remarks>
/// <para>
/// It is an object in native memory, which goes with its last reference. A plug-in with an open window may send itself a
/// message with such a list for every picture it draws: more than a hundred a second, with some kilobytes in each. As
/// managed objects they waited for the garbage collector, and that saw little reason to run (it knows nothing of the
/// native memory they held): one window took up to 90 MB a minute.
/// </para>
/// <para>
/// As in the SDK, what is set is copied, a pointer that was handed out is valid until the same name is set again or the
/// list goes, and a value that is not there leaves the caller's variable as it was.
/// </para>
/// </remarks>
internal static unsafe class Vst3HostAttributeList
{
	private enum Kind
	{
		Int,
		Float,
		String,
		Binary
	}

	private struct Entry
	{
		public Entry* Next;

		/// <summary>Behind the entry, in the same piece of memory.</summary>
		public byte* Name;

		public Kind Kind;

		/// <summary>A whole number, or a float's bits.</summary>
		public long Number;

		/// <summary>A string's characters (without an end), or the bytes.</summary>
		public void* Data;

		public uint Size;
	}

	private struct List
	{
		public void** Calls;

		public int References;

		public Entry* First;
	}

	private const int Ok = 0, NotFound = 1, NoInterface = -2147467262, BadArgument = -2147024809, NoMemory = -2147024882;

	private static readonly void** Calls = MakeCalls();

	private static int _alive;

	/// <summary>How many there are now (the tests).</summary>
	internal static int Alive => Volatile.Read(ref _alive);

	/// <summary>A new, empty one, with a reference for whoever gets it.</summary>
	public static nint Create()
	{
		List* list = (List*)NativeMemory.AllocZeroed((nuint)sizeof(List));
		list->Calls = Calls;
		list->References = 1;
		Interlocked.Increment(ref _alive);
		return (nint)list;
	}

	private static void** MakeCalls()
	{
		void** calls = (void**)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Vst3HostAttributeList), 11 * sizeof(void*));
		calls[0] = (delegate* unmanaged<List*, Guid*, void**, int>)&QueryInterface;
		calls[1] = (delegate* unmanaged<List*, uint>)&AddRef;
		calls[2] = (delegate* unmanaged<List*, uint>)&Release;
		calls[3] = (delegate* unmanaged<List*, byte*, long, int>)&SetInt;
		calls[4] = (delegate* unmanaged<List*, byte*, long*, int>)&GetInt;
		calls[5] = (delegate* unmanaged<List*, byte*, double, int>)&SetFloat;
		calls[6] = (delegate* unmanaged<List*, byte*, double*, int>)&GetFloat;
		calls[7] = (delegate* unmanaged<List*, byte*, char*, int>)&SetString;
		calls[8] = (delegate* unmanaged<List*, byte*, char*, uint, int>)&GetString;
		calls[9] = (delegate* unmanaged<List*, byte*, void*, uint, int>)&SetBinary;
		calls[10] = (delegate* unmanaged<List*, byte*, void**, uint*, int>)&GetBinary;
		return calls;
	}

	[UnmanagedCallersOnly]
	private static int QueryInterface(List* list, Guid* iid, void** obj)
	{
		if (obj == null)
		{
			return BadArgument;
		}
		*obj = null;
		if (iid == null || (*iid != Vst3StandardInterfaceIds.IAttributeList && *iid != Vst3StandardInterfaceIds.FUnknown))
		{
			return NoInterface;
		}
		Interlocked.Increment(ref list->References);
		*obj = list;
		return Ok;
	}

	[UnmanagedCallersOnly]
	private static uint AddRef(List* list)
	{
		return (uint)Interlocked.Increment(ref list->References);
	}

	[UnmanagedCallersOnly]
	private static uint Release(List* list)
	{
		int left = Interlocked.Decrement(ref list->References);
		if (left == 0)
		{
			for (Entry* entry = list->First; entry != null;)
			{
				Entry* next = entry->Next;
				NativeMemory.Free(entry->Data);
				NativeMemory.Free(entry);
				entry = next;
			}
			NativeMemory.Free(list);
			Interlocked.Decrement(ref _alive);
		}
		return (uint)left;
	}

	private static bool Same(byte* a, byte* b)
	{
		while (*a == *b)
		{
			if (*a == 0)
			{
				return true;
			}
			a++;
			b++;
		}
		return false;
	}

	private static Entry* Find(List* list, byte* name)
	{
		if (name == null)
		{
			return null;
		}
		Entry* entry = list->First;
		while (entry != null && !Same(entry->Name, name))
		{
			entry = entry->Next;
		}
		return entry;
	}

	private static Entry* Find(List* list, byte* name, Kind kind)
	{
		Entry* entry = Find(list, name);
		return entry != null && entry->Kind == kind ? entry : null;
	}

	/// <summary>Puts a value in the place of the one with that name; what is behind <paramref name="data" /> is copied.</summary>
	private static int Set(List* list, byte* name, Kind kind, long number, void* data = null, uint size = 0)
	{
		if (name == null)
		{
			return BadArgument;
		}
		try
		{
			// First the copy: the data may be what is there under that name now.
			void* copy = null;
			if (size != 0)
			{
				copy = data == null ? NativeMemory.AllocZeroed(size) : NativeMemory.Alloc(size);
				if (data != null)
				{
					NativeMemory.Copy(data, copy, size);
				}
			}
			Entry* entry = Find(list, name);
			if (entry == null)
			{
				nuint length = 1;
				while (name[length - 1] != 0)
				{
					length++;
				}
				entry = (Entry*)NativeMemory.AllocZeroed((nuint)sizeof(Entry) + length);
				entry->Name = (byte*)(entry + 1);
				NativeMemory.Copy(name, entry->Name, length);
				entry->Next = list->First;
				list->First = entry;
			}
			NativeMemory.Free(entry->Data);
			entry->Kind = kind;
			entry->Number = number;
			entry->Data = copy;
			entry->Size = size;
			return Ok;
		}
		catch (OutOfMemoryException)
		{
			return NoMemory;
		}
	}

	[UnmanagedCallersOnly]
	private static int SetInt(List* list, byte* name, long value)
	{
		return Set(list, name, Kind.Int, value);
	}

	[UnmanagedCallersOnly]
	private static int GetInt(List* list, byte* name, long* value)
	{
		Entry* entry = Find(list, name, Kind.Int);
		if (entry == null || value == null)
		{
			return NotFound;
		}
		*value = entry->Number;
		return Ok;
	}

	[UnmanagedCallersOnly]
	private static int SetFloat(List* list, byte* name, double value)
	{
		return Set(list, name, Kind.Float, BitConverter.DoubleToInt64Bits(value));
	}

	[UnmanagedCallersOnly]
	private static int GetFloat(List* list, byte* name, double* value)
	{
		Entry* entry = Find(list, name, Kind.Float);
		if (entry == null || value == null)
		{
			return NotFound;
		}
		*value = BitConverter.Int64BitsToDouble(entry->Number);
		return Ok;
	}

	[UnmanagedCallersOnly]
	private static int SetString(List* list, byte* name, char* value)
	{
		uint length = 0;
		while (value != null && value[length] != 0)
		{
			length++;
		}
		return Set(list, name, Kind.String, 0L, value, length * sizeof(char));
	}

	[UnmanagedCallersOnly]
	private static int GetString(List* list, byte* name, char* value, uint sizeInBytes)
	{
		Entry* entry = Find(list, name, Kind.String);
		if (entry == null)
		{
			return NotFound;
		}
		if (value == null || sizeInBytes < sizeof(char))
		{
			return BadArgument;
		}
		// Cut if it does not fit, and with an end in any case.
		Span<char> to = new Span<char>(value, (int)(sizeInBytes / sizeof(char)));
		to.Clear();
		new ReadOnlySpan<char>(entry->Data, Math.Min((int)(entry->Size / sizeof(char)), to.Length - 1)).CopyTo(to);
		return Ok;
	}

	[UnmanagedCallersOnly]
	private static int SetBinary(List* list, byte* name, void* data, uint sizeInBytes)
	{
		return Set(list, name, Kind.Binary, 0L, data, sizeInBytes);
	}

	[UnmanagedCallersOnly]
	private static int GetBinary(List* list, byte* name, void** data, uint* sizeInBytes)
	{
		Entry* entry = Find(list, name, Kind.Binary);
		if (entry == null || data == null || sizeInBytes == null)
		{
			if (data != null)
			{
				*data = null;
			}
			if (sizeInBytes != null)
			{
				*sizeInBytes = 0;
			}
			return NotFound;
		}
		*data = entry->Data;
		*sizeInBytes = entry->Size;
		return Ok;
	}
}
