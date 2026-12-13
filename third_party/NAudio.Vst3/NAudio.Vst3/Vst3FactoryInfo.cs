namespace NAudio.Vst3;

/// <summary>
/// Vendor / URL / email / flags returned by a VST 3 plug-in factory.
/// </summary>
public sealed record Vst3FactoryInfo(string Vendor, string Url, string Email, int Flags);
