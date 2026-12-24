using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// The host's <see cref="IMessage" />: a name and a <see cref="Vst3HostAttributeList" />, which a plug-in's processor and
/// its window send each other. In native memory, for the reason given there.
/// </summary>
/// <remarks>
/// The list is made when it is first asked for. As in the SDK, <c>getAttributes</c> hands it out without a reference of the
/// caller's own: the message holds one and gives it back when it goes.
/// </remarks>
internal static unsafe class Vst3HostMessage
{
	private struct Message
	{
		public void** Calls;

		public int References;

		public byte* Id;

		public nint Attributes;
	}

	private const int Ok = 0, NoInterface = -2147467262, BadArgument = -2147024809;

	private static readonly void** Calls = MakeCalls();

	private static int _alive;

	/// <summary>How many there are now (the tests).</summary>
	internal static int Alive => Volatile.Read(ref _alive);

	/// <summary>A new one without a name, with a reference for whoever gets it.</summary>
	public static nint Create()
	{
		Message* message = (Message*)NativeMemory.AllocZeroed((nuint)sizeof(Message));
		message->Calls = Calls;
		message->References = 1;
		Interlocked.Increment(ref _alive);
		return (nint)message;
	}

	private static void** MakeCalls()
	{
		void** calls = (void**)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Vst3HostMessage), 6 * sizeof(void*));
		calls[0] = (delegate* unmanaged<Message*, Guid*, void**, int>)&QueryInterface;
		calls[1] = (delegate* unmanaged<Message*, uint>)&AddRef;
		calls[2] = (delegate* unmanaged<Message*, uint>)&Release;
		calls[3] = (delegate* unmanaged<Message*, byte*>)&GetMessageId;
		calls[4] = (delegate* unmanaged<Message*, byte*, void>)&SetMessageId;
		calls[5] = (delegate* unmanaged<Message*, nint>)&GetAttributes;
		return calls;
	}

	[UnmanagedCallersOnly]
	private static int QueryInterface(Message* message, Guid* iid, void** obj)
	{
		if (obj == null)
		{
			return BadArgument;
		}
		*obj = null;
		if (iid == null || (*iid != Vst3StandardInterfaceIds.IMessage && *iid != Vst3StandardInterfaceIds.FUnknown))
		{
			return NoInterface;
		}
		Interlocked.Increment(ref message->References);
		*obj = message;
		return Ok;
	}

	[UnmanagedCallersOnly]
	private static uint AddRef(Message* message)
	{
		return (uint)Interlocked.Increment(ref message->References);
	}

	[UnmanagedCallersOnly]
	private static uint Release(Message* message)
	{
		int left = Interlocked.Decrement(ref message->References);
		if (left == 0)
		{
			NativeMemory.Free(message->Id);
			if (message->Attributes != IntPtr.Zero)
			{
				Marshal.Release(message->Attributes);
			}
			NativeMemory.Free(message);
			Interlocked.Decrement(ref _alive);
		}
		return (uint)left;
	}

	[UnmanagedCallersOnly]
	private static byte* GetMessageId(Message* message)
	{
		return message->Id;
	}

	[UnmanagedCallersOnly]
	private static void SetMessageId(Message* message, byte* id)
	{
		byte* copy = null;
		if (id != null)
		{
			nuint length = 1;
			while (id[length - 1] != 0)
			{
				length++;
			}
			try
			{
				copy = (byte*)NativeMemory.Alloc(length);
			}
			catch (OutOfMemoryException)
			{
				return;
			}
			NativeMemory.Copy(id, copy, length);
		}
		NativeMemory.Free(message->Id);
		message->Id = copy;
	}

	[UnmanagedCallersOnly]
	private static nint GetAttributes(Message* message)
	{
		if (message->Attributes == IntPtr.Zero)
		{
			try
			{
				message->Attributes = Vst3HostAttributeList.Create();
			}
			catch (OutOfMemoryException)
			{
			}
		}
		return message->Attributes;
	}
}
