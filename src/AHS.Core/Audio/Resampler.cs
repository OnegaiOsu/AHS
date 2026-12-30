namespace HSAssist.Core.Audio;

/// <summary>
/// Band-limited resampling with a Kaiser-windowed sinc filter (the same design as
/// resampy's "kaiser_best"). The filter is symmetric, so it adds no delay: an event at
/// time t in the input is at time t in the output, which matters for hit timing.
/// </summary>
public static class Resampler
{
    private const int ZeroCrossings = 64;
    private const int TableResolution = 512;              // filter samples per zero crossing
    private const double Rolloff = 0.9475937167399596;
    private const double KaiserBeta = 14.769656459379492;

    private static readonly Lazy<double[]> PrototypeFilter = new(BuildPrototype);

    public static AudioBuffer Resample(AudioBuffer audio, int targetRate)
    {
        if (audio.SampleRate == targetRate)
            return audio;
        var channels = new float[audio.ChannelCount][];
        for (int c = 0; c < audio.ChannelCount; c++)
            channels[c] = Resample(audio.Channels[c], audio.SampleRate, targetRate);
        return new AudioBuffer(targetRate, channels);
    }

    public static float[] Resample(float[] input, int sourceRate, int targetRate)
    {
        if (sourceRate == targetRate)
            return (float[])input.Clone();

        double ratio = (double)targetRate / sourceRate;
        int outputLength = (int)Math.Ceiling(input.Length * ratio);
        var output = new float[outputLength];

        // When downsampling, the filter is widened (cutoff lowered) to remove aliases.
        double scale = Math.Min(1.0, ratio);
        double[] filter = PrototypeFilter.Value;
        double tableStep = scale * TableResolution;       // table index advance per input sample
        int taps = (int)Math.Ceiling((filter.Length - 1) / tableStep);

        const int blockSize = 16384;
        int blocks = (outputLength + blockSize - 1) / blockSize;
        Parallel.For(0, blocks, block =>
        {
            int end = Math.Min(outputLength, (block + 1) * blockSize);
            for (int n = block * blockSize; n < end; n++)
            {
                double time = n / ratio;                     // position in input samples
                int index = (int)Math.Floor(time);
                double frac = time - index;
                double sum = 0;

                // Left wing: samples index, index-1, ...
                for (int k = 0; k <= taps; k++)
                {
                    int i = index - k;
                    if (i < 0) break;
                    double weight = Lookup(filter, (frac + k) * tableStep);
                    if (weight == 0) break;
                    if (i < input.Length) sum += input[i] * weight;
                }
                // Right wing: samples index+1, index+2, ...
                for (int k = 0; k <= taps; k++)
                {
                    int i = index + 1 + k;
                    if (i >= input.Length) break;
                    double weight = Lookup(filter, (1 - frac + k) * tableStep);
                    if (weight == 0) break;
                    sum += input[i] * weight;
                }
                output[n] = (float)(sum * scale);
            }
        });
        return output;
    }

    private static double Lookup(double[] table, double position)
    {
        int i = (int)position;
        if (i >= table.Length - 1) return 0;
        double t = position - i;
        return table[i] + t * (table[i + 1] - table[i]);
    }

    /// <summary>Right half of the windowed-sinc low-pass prototype, sampled TableResolution times per zero crossing.</summary>
    private static double[] BuildPrototype()
    {
        int length = ZeroCrossings * TableResolution + 1;
        var table = new double[length];
        double i0Beta = BesselI0(KaiserBeta);
        for (int i = 0; i < length; i++)
        {
            double x = (double)i / TableResolution;     // in units of zero crossings of the unscaled sinc
            double sinc = x == 0 ? 1 : Math.Sin(Math.PI * x * Rolloff) / (Math.PI * x * Rolloff);
            double r = (double)i / (length - 1);
            double window = BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0Beta;
            table[i] = Rolloff * sinc * window;
        }
        return table;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, halfX = x / 2;
        for (int k = 1; k < 200; k++)
        {
            term *= halfX / k;
            double t2 = term * term;
            sum += t2;
            if (t2 < sum * 1e-17) break;
        }
        return sum;
    }
}
