using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side managed implementation of <see cref="T:NAudio.Vst3.Interop.IBStream" /> (plus the
/// <see cref="T:NAudio.Vst3.Interop.ISizeableStream" /> and <see cref="T:NAudio.Vst3.Interop.IStreamAttributes" /> extensions) backed by a
/// <see cref="T:System.IO.MemoryStream" />. Used for state save / load and for shuttling the component-state
/// blob into <c>IEditController::setComponentState</c>.
/// </summary>
/// <remarks>
/// <para>
/// Source-generated CCW via <c>[GeneratedComClass]</c>. The plug-in calls into the stream the
/// same way it would call into the SDK's <c>Steinberg::MemoryStream</c>: read/write are advisory
/// (the plug-in chooses the size), seek supports the three standard modes, tell returns the
/// current position.
/// </para>
/// <para>
/// The optional out-parameter pointers on <see cref="M:NAudio.Vst3.Interop.IBStream.Read(System.IntPtr,System.Int32,System.IntPtr)" />, <see cref="M:NAudio.Vst3.Interop.IBStream.Write(System.IntPtr,System.Int32,System.IntPtr)" />,
/// and <see cref="M:NAudio.Vst3.Interop.IBStream.Seek(System.Int64,NAudio.Vst3.Interop.StreamSeekMode,System.IntPtr)" /> may be null — the SDK defines them as defaulted-to-nullptr in
/// C++ and JUCE's wrapper exercises that path. We manually deref only when non-null.
/// </para>
/// <para>
/// Lifetime: keep the managed instance alive (rooted on the caller's stack or field) for as
/// long as the plug-in might still be using the native pointer. The CCW is released when no
/// native references remain. The lazily-created <see cref="M:NAudio.Vst3.Interop.IStreamAttributes.GetAttributes" />
/// list is held by one native ref and released from the finalizer.
/// </para>
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3MemoryStream : IBStream, ISizeableStream, IStreamAttributes, IDisposable
{
	private readonly MemoryStream _stream;

	private Vst3HostAttributeList? _attributes;

	private nint _attributesPtr;

	public Vst3MemoryStream()
	{
		_stream = new MemoryStream();
	}

	public Vst3MemoryStream(byte[] initialBytes)
	{
		_stream = new MemoryStream();
		_stream.Write(initialBytes, 0, initialBytes.Length);
		_stream.Position = 0L;
	}

	/// <summary>Snapshot of the bytes currently written to the stream.</summary>
	public byte[] ToArray()
	{
		return _stream.ToArray();
	}

	public unsafe int Read(nint buffer, int numBytes, nint numBytesRead)
	{
		if (buffer == IntPtr.Zero || numBytes < 0)
		{
			if (numBytesRead != IntPtr.Zero)
			{
				*(int*)numBytesRead = 0;
			}
			return -2147024809;
		}
		Span<byte> buffer2 = new Span<byte>((void*)buffer, numBytes);
		int num = _stream.Read(buffer2);
		if (num < numBytes)
		{
			buffer2.Slice(num).Clear();
		}
		if (numBytesRead != IntPtr.Zero)
		{
			*(int*)numBytesRead = num;
		}
		return 0;
	}

	public unsafe int Write(nint buffer, int numBytes, nint numBytesWritten)
	{
		if (buffer == IntPtr.Zero || numBytes < 0)
		{
			if (numBytesWritten != IntPtr.Zero)
			{
				*(int*)numBytesWritten = 0;
			}
			return -2147024809;
		}
		ReadOnlySpan<byte> buffer2 = new ReadOnlySpan<byte>((void*)buffer, numBytes);
		_stream.Write(buffer2);
		if (numBytesWritten != IntPtr.Zero)
		{
			*(int*)numBytesWritten = numBytes;
		}
		return 0;
	}

	public unsafe int Seek(long pos, StreamSeekMode mode, nint result)
	{
		SeekOrigin origin = mode switch
		{
			StreamSeekMode.Set => SeekOrigin.Begin, 
			StreamSeekMode.Cur => SeekOrigin.Current, 
			StreamSeekMode.End => SeekOrigin.End, 
			_ => SeekOrigin.Begin, 
		};
		try
		{
			long num = _stream.Seek(pos, origin);
			if (result != IntPtr.Zero)
			{
				*(long*)result = num;
			}
			return 0;
		}
		catch
		{
			if (result != IntPtr.Zero)
			{
				*(long*)result = _stream.Position;
			}
			return -2147024809;
		}
	}

	public unsafe int Tell(nint pos)
	{
		if (pos != IntPtr.Zero)
		{
			*(long*)pos = _stream.Position;
		}
		return 0;
	}

	public int GetStreamSize(out long size)
	{
		size = _stream.Length;
		return 0;
	}

	public int SetStreamSize(long size)
	{
		if (size < 0)
		{
			return -2147024809;
		}
		try
		{
			_stream.SetLength(size);
			return 0;
		}
		catch
		{
			return -2147467259;
		}
	}

	public unsafe int GetFileName(nint name)
	{
		if (name != IntPtr.Zero)
		{
			*(short*)name = 0;
		}
		return 1;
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

	public void Dispose()
	{
		ReleaseAttributesPtr();
		_stream.Dispose();
		GC.SuppressFinalize(this);
	}

	~Vst3MemoryStream()
	{
		ReleaseAttributesPtr();
	}

	private void ReleaseAttributesPtr()
	{
		if (_attributesPtr != IntPtr.Zero)
		{
			Marshal.Release(_attributesPtr);
			_attributesPtr = IntPtr.Zero;
		}
		_attributes = null;
	}
}
