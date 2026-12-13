using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side <c>IHostApplication</c> (+ <c>IPlugInterfaceSupport</c>) implementation passed to a
/// plug-in as the <c>context</c> argument of <c>IPluginBase::initialize</c>.
/// </summary>
/// <remarks>
/// <para>
/// Source-generated CCW (<c>[GeneratedComClass]</c>) — implements two VST 3 interfaces so a
/// plug-in's <c>queryInterface</c> on the host pointer reaches either of them.
/// </para>
/// <para>
/// <see cref="M:NAudio.Vst3.Hosting.Vst3HostApplication.CreateInstance(System.IntPtr,System.IntPtr,System.IntPtr@)" /> mints host-side <see cref="T:NAudio.Vst3.Hosting.Vst3HostMessage" /> and
/// <see cref="T:NAudio.Vst3.Hosting.Vst3HostAttributeList" /> CCWs on demand. JUCE-wrapped plug-ins lean on
/// <c>IAttributeList</c> during <c>IComponent::getState</c>, so this entry point gates state
/// save/load for the most popular wrapper.
/// </para>
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3HostApplication : IHostApplication, IPlugInterfaceSupport
{
	/// <summary>Name reported to the plug-in. Kept short — the buffer is 128 UTF-16 chars.</summary>
	public const string HostName = "NAudio.Vst3";

	private static readonly Guid[] SupportedInterfaces = new Guid[7]
	{
		Vst3StandardInterfaceIds.IHostApplication,
		Vst3StandardInterfaceIds.IPlugInterfaceSupport,
		Vst3StandardInterfaceIds.IComponentHandler,
		Vst3StandardInterfaceIds.IConnectionPoint,
		Vst3StandardInterfaceIds.IBStream,
		Vst3StandardInterfaceIds.IMessage,
		Vst3StandardInterfaceIds.IAttributeList
	};

	public unsafe int GetName(nint name)
	{
		if (name == IntPtr.Zero)
		{
			return -2147024809;
		}
		Span<char> destination = new Span<char>((void*)name, 128);
		destination.Clear();
		ReadOnlySpan<char> readOnlySpan = "NAudio.Vst3";
		readOnlySpan[..Math.Min(readOnlySpan.Length, destination.Length - 1)].CopyTo(destination);
		return 0;
	}

	public int CreateInstance(nint cid, nint iid, out nint obj)
	{
		obj = IntPtr.Zero;
		if (cid == IntPtr.Zero || iid == IntPtr.Zero)
		{
			return 1;
		}
		Guid guid = ReadTuid(cid);
		Guid guid2 = ReadTuid(iid);
		if (guid == Vst3StandardInterfaceIds.IMessage && guid2 == Vst3StandardInterfaceIds.IMessage)
		{
			obj = CreateCcw(new Vst3HostMessage(), guid2);
			return (obj == IntPtr.Zero) ? 1 : 0;
		}
		if (guid == Vst3StandardInterfaceIds.IAttributeList && guid2 == Vst3StandardInterfaceIds.IAttributeList)
		{
			obj = CreateCcw(new Vst3HostAttributeList(), guid2);
			return (obj == IntPtr.Zero) ? 1 : 0;
		}
		return 1;
	}

	public int IsPlugInterfaceSupported(nint iid)
	{
		if (iid == IntPtr.Zero)
		{
			return 1;
		}
		Guid guid = ReadTuid(iid);
		Guid[] supportedInterfaces = SupportedInterfaces;
		for (int i = 0; i < supportedInterfaces.Length; i++)
		{
			if (supportedInterfaces[i] == guid)
			{
				return 0;
			}
		}
		return 1;
	}

	private static nint CreateCcw(object ccwTarget, Guid iidGuid)
	{
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(ccwTarget, CreateComInterfaceFlags.None);
		try
		{
			nint ppv;
			return (Marshal.QueryInterface(orCreateComInterfaceForObject, in iidGuid, out ppv) == 0) ? ppv : IntPtr.Zero;
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
	}

	private unsafe static Guid ReadTuid(nint ptr)
	{
		return new Guid(new ReadOnlySpan<byte>((void*)ptr, 16));
	}
}
