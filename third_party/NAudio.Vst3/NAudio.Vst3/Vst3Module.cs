using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3;

/// <summary>
/// A loaded VST 3® plug-in module — the host's handle to a single <c>.vst3</c> file or bundle.
/// </summary>
/// <remarks>
/// <para>
/// Phase 0 surface — only enough to walk the plug-in factory and enumerate its classes. Plug-in
/// instantiation, audio processing, UI hosting, MIDI events, and parameter access land in
/// later phases (see <c>Docs/Architecture/Vst3Hosting.md</c>).
/// </para>
/// <para>
/// VST is a registered trademark of Steinberg Media Technologies GmbH.
/// </para>
/// </remarks>
public sealed class Vst3Module : IDisposable
{
	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	private delegate nint GetPluginFactoryDelegate();

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	private delegate byte InitDllDelegate();

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	private delegate byte ExitDllDelegate();

	private const string GetPluginFactoryExport = "GetPluginFactory";

	private const string InitDllExport = "InitDll";

	private const string ExitDllExport = "ExitDll";

	private nint _moduleHandle;

	private IPluginFactory? _factory;

	private bool _initDllCalled;

	/// <summary>The resolved path of the loaded native module.</summary>
	public string Path { get; private init; } = string.Empty;

	private Vst3Module(nint moduleHandle, IPluginFactory factory, bool initDllCalled)
	{
		_moduleHandle = moduleHandle;
		_factory = factory;
		_initDllCalled = initDllCalled;
	}

	/// <summary>
	/// Loads the <c>.vst3</c> at <paramref name="path" />. Accepts either a bare DLL or a VST 3
	/// folder bundle — for the bundle form, the inner
	/// <c>Contents/x86_64-win/&lt;Plugin&gt;.vst3</c> binary is resolved automatically.
	/// </summary>
	public static Vst3Module Load(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path, "path");
		string text = ResolveBundleBinary(path);
		nint num = NativeLibrary.Load(text);
		bool flag = false;
		IPluginFactory pluginFactory = null;
		nint num2 = IntPtr.Zero;
		try
		{
			if (NativeLibrary.TryGetExport(num, "InitDll", out var address))
			{
				Marshal.GetDelegateForFunctionPointer<InitDllDelegate>(address)();
				flag = true;
			}
			num2 = Marshal.GetDelegateForFunctionPointer<GetPluginFactoryDelegate>(NativeLibrary.GetExport(num, "GetPluginFactory"))();
			if (num2 == IntPtr.Zero)
			{
				throw new InvalidOperationException("GetPluginFactory returned null for '" + text + "'.");
			}
			pluginFactory = (IPluginFactory)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(num2, CreateObjectFlags.UniqueInstance);
			return new Vst3Module(num, pluginFactory, flag)
			{
				Path = text
			};
		}
		catch
		{
			if (flag && NativeLibrary.TryGetExport(num, "ExitDll", out var address2))
			{
				Marshal.GetDelegateForFunctionPointer<ExitDllDelegate>(address2)();
			}
			NativeLibrary.Free(num);
			throw;
		}
		finally
		{
			if (num2 != IntPtr.Zero)
			{
				Marshal.Release(num2);
			}
		}
	}

	/// <summary>Reads the factory's vendor / url / email metadata.</summary>
	public unsafe Vst3FactoryInfo GetFactoryInfo()
	{
		int factoryInfo = (_factory ?? throw new ObjectDisposedException("Vst3Module")).GetFactoryInfo(out var info);
		if (factoryInfo != 0)
		{
			throw new InvalidOperationException($"IPluginFactory::getFactoryInfo failed (HRESULT 0x{factoryInfo:X8}).");
		}
		return new Vst3FactoryInfo(ReadUtf8(info.Vendor, 64), ReadUtf8(info.Url, 256), ReadUtf8(info.Email, 128), info.Flags);
	}

	/// <summary>
	/// Enumerates every class exported by the factory. Uses <c>IPluginFactory3</c> when
	/// available (unicode strings, version metadata), falling back to v2 and finally v1.
	/// </summary>
	public IReadOnlyList<Vst3ClassInfo> GetClasses()
	{
		IPluginFactory pluginFactory = _factory ?? throw new ObjectDisposedException("Vst3Module");
		int num = pluginFactory.CountClasses();
		if (num <= 0)
		{
			return Array.Empty<Vst3ClassInfo>();
		}
		IPluginFactory3 pluginFactory2 = pluginFactory as IPluginFactory3;
		IPluginFactory2 pluginFactory3 = pluginFactory as IPluginFactory2;
		List<Vst3ClassInfo> list = new List<Vst3ClassInfo>(num);
		for (int i = 0; i < num; i++)
		{
			PClassInfo2 info2;
			PClassInfo info3;
			if (pluginFactory2 != null && pluginFactory2.GetClassInfoUnicode(i, out var info) == 0)
			{
				list.Add(FromUnicodeInfo(info));
			}
			else if (pluginFactory3 != null && pluginFactory3.GetClassInfo2(i, out info2) == 0)
			{
				list.Add(FromV2Info(info2));
			}
			else if (pluginFactory.GetClassInfo(i, out info3) == 0)
			{
				list.Add(FromV1Info(info3));
			}
		}
		return list;
	}

	/// <summary>
	/// Instantiates a plug-in for the given class. The class is normally one of the
	/// <c>"Audio Module Class"</c> entries returned by <see cref="M:NAudio.Vst3.Vst3Module.GetClasses" />.
	/// </summary>
	/// <param name="classInfo">The class descriptor (typically from <see cref="M:NAudio.Vst3.Vst3Module.GetClasses" />).</param>
	/// <param name="sampleRate">Sample rate to configure on the plug-in (e.g. 44100, 48000).</param>
	/// <param name="maxBlockSize">Maximum block size in samples the host will request per process call.</param>
	/// <remarks>
	/// Phase 2: only stereo-in / stereo-out audio effects are supported. The returned plug-in
	/// instance must be disposed before the parent <see cref="T:NAudio.Vst3.Vst3Module" />.
	/// </remarks>
	public Vst3Plugin CreatePlugin(Vst3ClassInfo classInfo, int sampleRate, int maxBlockSize)
	{
		return CreatePlugin(classInfo, sampleRate, maxBlockSize, null);
	}

	/// <summary>HSAssist: creates the plug-in with the given <see cref="Vst3PluginOptions"/> (process mode, note ids, contexts).</summary>
	public Vst3Plugin CreatePlugin(Vst3ClassInfo classInfo, int sampleRate, int maxBlockSize, Vst3PluginOptions? options)
	{
		IPluginFactory? factory = _factory ?? throw new ObjectDisposedException("Vst3Module");
		ArgumentNullException.ThrowIfNull(classInfo, "classInfo");
		return new Vst3Plugin(factory, classInfo, sampleRate, maxBlockSize, options);
	}

	/// <inheritdoc />
	public void Dispose()
	{
		if (_factory != null)
		{
			((ComObject)(object)_factory).FinalRelease();
			_factory = null;
		}
		if (_moduleHandle != IntPtr.Zero)
		{
			if (_initDllCalled && NativeLibrary.TryGetExport(_moduleHandle, "ExitDll", out var address))
			{
				Marshal.GetDelegateForFunctionPointer<ExitDllDelegate>(address)();
				_initDllCalled = false;
			}
			NativeLibrary.Free(_moduleHandle);
			_moduleHandle = IntPtr.Zero;
		}
	}

	private static string ResolveBundleBinary(string path)
	{
		if (File.Exists(path))
		{
			return path;
		}
		if (Directory.Exists(path))
		{
			string fileNameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(path);
			string text = System.IO.Path.Combine(path, "Contents", "x86_64-win", fileNameWithoutExtension + ".vst3");
			if (File.Exists(text))
			{
				return text;
			}
		}
		throw new FileNotFoundException("Could not resolve a VST 3 module binary from '" + path + "'.", path);
	}

	private unsafe static string ReadUtf8(byte* buffer, int maxBytes)
	{
		ReadOnlySpan<byte> readOnlySpan = new ReadOnlySpan<byte>(buffer, maxBytes);
		int num = readOnlySpan.IndexOf((byte)0);
		if (num >= 0)
		{
			readOnlySpan = readOnlySpan.Slice(0, num);
		}
		return Encoding.UTF8.GetString(readOnlySpan);
	}

	private unsafe static string ReadUtf8Fixed(byte* buffer, int maxBytes)
	{
		return ReadUtf8(buffer, maxBytes);
	}

	private unsafe static string ReadUtf16(char* buffer, int maxChars)
	{
		ReadOnlySpan<char> readOnlySpan = new ReadOnlySpan<char>(buffer, maxChars);
		int num = readOnlySpan.IndexOf('\0');
		if (num >= 0)
		{
			readOnlySpan = readOnlySpan.Slice(0, num);
		}
		return new string(readOnlySpan);
	}

	private unsafe static Vst3ClassInfo FromV1Info(PClassInfo info)
	{
		return new Vst3ClassInfo(Vst3Tuid.Format(info.Cid), ReadUtf8Fixed(info.Category, 32), ReadUtf8Fixed(info.Name, 64), string.Empty, string.Empty, string.Empty, string.Empty);
	}

	private unsafe static Vst3ClassInfo FromV2Info(PClassInfo2 info)
	{
		return new Vst3ClassInfo(Vst3Tuid.Format(info.Cid), ReadUtf8Fixed(info.Category, 32), ReadUtf8Fixed(info.Name, 64), ReadUtf8Fixed(info.Vendor, 64), ReadUtf8Fixed(info.Version, 64), ReadUtf8Fixed(info.SdkVersion, 64), ReadUtf8Fixed(info.SubCategories, 128));
	}

	private unsafe static Vst3ClassInfo FromUnicodeInfo(PClassInfoW info)
	{
		return new Vst3ClassInfo(Vst3Tuid.Format(info.Cid), ReadUtf8Fixed(info.Category, 32), ReadUtf16(info.Name, 64), ReadUtf16(info.Vendor, 64), ReadUtf16(info.Version, 64), ReadUtf16(info.SdkVersion, 64), ReadUtf8Fixed(info.SubCategories, 128));
	}
}
