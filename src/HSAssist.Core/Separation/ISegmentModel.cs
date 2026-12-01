namespace HSAssist.Core.Separation;

/// <summary>
/// One forward pass of a separation network over a fixed-length segment.
/// <see cref="ChunkedSeparator"/> turns any segment model into a full-track <see cref="IStemSeparator"/>,
/// so chunking, overlap and shifts are written once for every model.
/// </summary>
public interface ISegmentModel : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    int SegmentLength { get; }
    IReadOnlyList<string> Stems { get; }

    /// <summary>Separates one segment: <c>[channel][SegmentLength]</c> to <c>[stem][channel][SegmentLength]</c>.</summary>
    float[][][] Run(float[][] segment);
}
