using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side managed implementation of <see cref="T:NAudio.Vst3.Interop.IMessage" /> — a named bag with an owned
/// <see cref="T:NAudio.Vst3.Interop.IAttributeList" />, returned from <see cref="M:NAudio.Vst3.Hosting.Vst3HostApplication.CreateInstance(System.IntPtr,System.IntPtr,System.IntPtr@)" />
/// when the plug-in asks for <c>IMessage::iid</c>.
/// </summary>
/// <remarks>
/// The owned <see cref="T:NAudio.Vst3.Hosting.Vst3HostAttributeList" /> is materialised lazily on the first call to
/// <see cref="M:NAudio.Vst3.Hosting.Vst3HostMessage.GetAttributes" />. Per the SDK convention <see cref="M:NAudio.Vst3.Hosting.Vst3HostMessage.GetAttributes" /> returns a
/// borrowed pointer (the caller does not <c>Release</c> it); we hold one native ref on the
/// attribute list to keep it alive for the lifetime of this message and release it from the
/// finalizer once the message's own native refcount drops to zero.
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3HostMessage : IMessage
{
	private nint _messageId;

	private Vst3HostAttributeList? _attributes;

	private nint _attributesPtr;

	public nint GetMessageId()
	{
		return _messageId;
	}

	public unsafe void SetMessageId(nint id)
	{
		if (_messageId != IntPtr.Zero)
		{
			NativeMemory.Free((void*)_messageId);
			_messageId = IntPtr.Zero;
		}
		if (id != IntPtr.Zero)
		{
			ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)id);
			if (bytes.IsEmpty)
			{
				_messageId = (nint)NativeMemory.AllocZeroed(1u);
				return;
			}
			string s = Encoding.UTF8.GetString(bytes);
			byte[] bytes2 = Encoding.UTF8.GetBytes(s);
			byte* ptr = (byte*)NativeMemory.Alloc((nuint)bytes2.Length + (nuint)1u);
			bytes2.AsSpan().CopyTo(new Span<byte>(ptr, bytes2.Length));
			ptr[bytes2.Length] = 0;
			_messageId = (nint)ptr;
		}
	}

	public nint GetAttributes()
	{
		if (_attributesPtr == IntPtr.Zero)
		{
			_attributes = new Vst3HostAttributeList();
			nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(_attributes, CreateComInterfaceFlags.None);
			try
			{
				Guid iid = Vst3StandardInterfaceIds.IAttributeList;
				if (Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out _attributesPtr) != 0 || _attributesPtr == IntPtr.Zero)
				{
					_attributesPtr = IntPtr.Zero;
					return IntPtr.Zero;
				}
			}
			finally
			{
				Marshal.Release(orCreateComInterfaceForObject);
			}
		}
		return _attributesPtr;
	}

	unsafe ~Vst3HostMessage()
	{
		if (_messageId != IntPtr.Zero)
		{
			NativeMemory.Free((void*)_messageId);
			_messageId = IntPtr.Zero;
		}
		if (_attributesPtr != IntPtr.Zero)
		{
			Marshal.Release(_attributesPtr);
			_attributesPtr = IntPtr.Zero;
		}
		_attributes = null;
	}
}
