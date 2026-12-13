using System;
using System.Collections.Generic;
using System.IO;

namespace NAudio.Vst3;

/// <summary>
/// Scans the standard VST 3 plug-in folders for installed modules.
/// </summary>
/// <remarks>
/// <para>
/// Phase 1 surface — pure file-system enumeration. The scanner does <em>not</em> load any of the
/// discovered modules, so it's safe to call at startup against a large plug-in collection without
/// paying native-load costs.
/// </para>
/// <para>
/// The default search paths follow Steinberg's documented locations
/// (<a href="https://steinbergmedia.github.io/vst3_dev_portal/pages/Technical+Documentation/Locations+Format/Plugin+Locations.html">Plugin Locations</a>):
/// </para>
/// <list type="bullet">
///   <item><description><c>%CommonProgramFiles%\VST3</c> — system-wide</description></item>
///   <item><description><c>%LOCALAPPDATA%\Programs\Common\VST3</c> — per-user</description></item>
/// </list>
/// </remarks>
public static class Vst3PluginScanner
{
	private static readonly IReadOnlyList<string> _defaultSearchPaths = ComputeDefaultSearchPaths();

	private const int MaxScanDepth = 16;

	/// <summary>
	/// The standard VST 3 search paths used by <see cref="M:NAudio.Vst3.Vst3PluginScanner.EnumerateInstalled" />. Exposed so
	/// callers can display them or pass them to <see cref="M:NAudio.Vst3.Vst3PluginScanner.EnumerateIn(System.String)" /> individually.
	/// </summary>
	public static IReadOnlyList<string> DefaultSearchPaths => _defaultSearchPaths;

	/// <summary>
	/// Enumerates every <c>.vst3</c> entry across the <see cref="P:NAudio.Vst3.Vst3PluginScanner.DefaultSearchPaths" />. Results
	/// are ordered case-insensitively by name within each folder; entries that appear in more
	/// than one folder are returned multiple times — callers that want a unique list should
	/// deduplicate by <see cref="P:NAudio.Vst3.Vst3ModuleInfo.Name" />.
	/// </summary>
	public static IReadOnlyList<Vst3ModuleInfo> EnumerateInstalled()
	{
		List<Vst3ModuleInfo> list = new List<Vst3ModuleInfo>();
		foreach (string defaultSearchPath in _defaultSearchPaths)
		{
			list.AddRange(EnumerateIn(defaultSearchPath));
		}
		return list;
	}

	/// <summary>
	/// Enumerates the <c>.vst3</c> entries in a folder and any of its sub-folders, treating each
	/// <c>.vst3</c> entry as a leaf (we never descend into a bundle, even though the bundle is
	/// itself a directory). Vendor sub-folders like <c>VST3\iZotope\Ozone 11.vst3</c> and
	/// <c>VST3\Line 6\Helix Native.vst3</c> are part of the VST 3 spec, so a flat
	/// top-level-only scan would miss them.
	/// </summary>
	/// <remarks>
	/// Returns an empty list if the folder does not exist. I/O errors on individual sub-folders
	/// (e.g. access-denied) are silently skipped so a single permission glitch can't blackhole the
	/// whole scan.
	/// </remarks>
	public static IReadOnlyList<Vst3ModuleInfo> EnumerateIn(string folder)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(folder, "folder");
		if (!Directory.Exists(folder))
		{
			return Array.Empty<Vst3ModuleInfo>();
		}
		List<Vst3ModuleInfo> list = new List<Vst3ModuleInfo>();
		EnumerateRecursive(folder, list);
		list.Sort((Vst3ModuleInfo a, Vst3ModuleInfo b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
		return list;
	}

	private static void EnumerateRecursive(string folder, List<Vst3ModuleInfo> results, int depth = 0)
	{
		if (depth > 16)
		{
			return;
		}
		string[] fileSystemEntries;
		try
		{
			fileSystemEntries = Directory.GetFileSystemEntries(folder, "*.vst3");
		}
		catch (UnauthorizedAccessException)
		{
			return;
		}
		catch (DirectoryNotFoundException)
		{
			return;
		}
		string[] array = fileSystemEntries;
		foreach (string path in array)
		{
			results.Add(new Vst3ModuleInfo(path, Path.GetFileNameWithoutExtension(path)));
		}
		string[] directories;
		try
		{
			directories = Directory.GetDirectories(folder);
		}
		catch (UnauthorizedAccessException)
		{
			return;
		}
		catch (DirectoryNotFoundException)
		{
			return;
		}
		array = directories;
		foreach (string text in array)
		{
			if (!Path.GetExtension(text).Equals(".vst3", StringComparison.OrdinalIgnoreCase))
			{
				EnumerateRecursive(text, results, depth + 1);
			}
		}
	}

	private static IReadOnlyList<string> ComputeDefaultSearchPaths()
	{
		return new string[2]
		{
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Common", "VST3")
		};
	}
}
