namespace HSAssist.Core.Refinement;

public enum TemplateAdaptation
{
    /// <summary>Templates never change.</summary>
    Fixed,
    /// <summary>Templates move toward the song's sound but are pulled back toward the sample, the pull
    /// easing from 0.8 to 0.15 over the iterations (the research's recommended setting).</summary>
    SemiAdaptive,
    /// <summary>Templates adapt freely (worst in the research; kept for comparison).</summary>
    Free,
}

/// <param name="Iterations">Multiplicative-update rounds (the prototype used 70 to 80).</param>
/// <param name="BackgroundComponents">Free 1-frame components that absorb everything the templates do not explain.</param>
public sealed record NmfdOptions(
    int Iterations = 70,
    int BackgroundComponents = 8,
    TemplateAdaptation Adaptation = TemplateAdaptation.SemiAdaptive,
    double PullStart = 0.8,
    double PullEnd = 0.15,
    int Seed = 0);

/// <summary>Fit result: one activation curve per template (frame-wise), plus the reconstructions.</summary>
public sealed class NmfdResult
{
    public required float[][] Activations { get; init; }       // [template][frame]
    public required float[][] Parts { get; init; }             // [template][band * frames + frame]
    public required float[] Background { get; init; }          // [band * frames + frame]
    public required int Frames { get; init; }
}

/// <summary>
/// Non-negative matrix factor deconvolution with the KL divergence and multiplicative updates
/// (Smaragdis 2004; the drum-transcription use as in Dittmar and Gärtner 2014), ported from the
/// research prototype. The spectrogram V is explained as
/// <c>V ≈ B·C + Σ_k Σ_τ W_k[:, τ] · H_k[t − τ]</c>: each template W_k (bands × lags) is placed
/// wherever its activation H_k fires, and free background components B·C take the rest.
/// </summary>
public static class Nmfd
{
    private const float Eps = 1e-9f;

    /// <param name="initialActivations">Optional starting activation per template (null entries start
    /// from small random values). Seeding with known hit positions makes the fit converge on them.</param>
    public static NmfdResult Fit(MelSpectrogram spectrogram, IReadOnlyList<DrumTemplate> templates, NmfdOptions? options = null,
                                 IReadOnlyList<float[]?>? initialActivations = null)
    {
        options ??= new NmfdOptions();
        int F = spectrogram.Bands, T = spectrogram.Frames, K = templates.Count, G = options.BackgroundComponents;
        var V = spectrogram.Data.Select(v => v + Eps).ToArray();
        double meanV = V.Average(v => (double)v);
        var random = new Random(options.Seed);

        var H = new float[K][];
        for (int k = 0; k < K; k++)
        {
            if (initialActivations?[k] is { } seed)
                H[k] = seed.Select(v => v + 1e-4f).ToArray();
            else
                H[k] = Enumerable.Range(0, T).Select(_ => (float)(meanV * F / Math.Max(K, 1) * 0.02 * (0.5 + random.NextDouble()))).ToArray();
        }
        var B = new float[F * G];
        for (int i = 0; i < B.Length; i++) B[i] = (float)(random.NextDouble() + 0.1);
        NormaliseColumns(B, F, G);
        var C = new float[G * T];
        for (int i = 0; i < C.Length; i++) C[i] = (float)(meanV * F / Math.Max(G, 1) * 0.5 * (0.5 + random.NextDouble()));

        var lambda = new float[F * T];
        var ratio = new float[F * T];
        for (int iteration = 0; iteration < options.Iterations; iteration++)
        {
            // Activations and background gains from the current model.
            Reconstruct(lambda, B, C, templates, H, F, T, G);
            Ratio(ratio, V, lambda);
            for (int k = 0; k < K; k++)
                UpdateActivation(H[k], templates[k], ratio, F, T);
            UpdateGains(C, B, ratio, F, T, G);

            // Background spectra and templates from the refreshed model.
            Reconstruct(lambda, B, C, templates, H, F, T, G);
            Ratio(ratio, V, lambda);
            UpdateBackground(B, C, ratio, F, T, G);
            if (options.Adaptation != TemplateAdaptation.Fixed)
            {
                double progress = (double)iteration / Math.Max(options.Iterations - 1, 1);
                double pull = options.Adaptation == TemplateAdaptation.SemiAdaptive
                    ? options.PullStart + (options.PullEnd - options.PullStart) * progress : 0;
                for (int k = 0; k < K; k++)
                    UpdateTemplate(templates[k], H[k], ratio, F, T, pull);
            }
        }

        var parts = new float[K][];
        for (int k = 0; k < K; k++)
        {
            parts[k] = new float[F * T];
            AddConvolution(parts[k], templates[k], H[k], F, T);
        }
        var background = new float[F * T];
        AddBackground(background, B, C, F, T, G);
        return new NmfdResult { Activations = H, Parts = parts, Background = background, Frames = T };
    }

    private static void Reconstruct(float[] lambda, float[] B, float[] C, IReadOnlyList<DrumTemplate> templates, float[][] H, int F, int T, int G)
    {
        Array.Fill(lambda, Eps);
        AddBackground(lambda, B, C, F, T, G);
        for (int k = 0; k < templates.Count; k++)
            AddConvolution(lambda, templates[k], H[k], F, T);
    }

    private static void AddBackground(float[] target, float[] B, float[] C, int F, int T, int G)
    {
        Parallel.For(0, F, f =>
        {
            int row = f * T;
            for (int g = 0; g < G; g++)
            {
                float b = B[f * G + g];
                int c = g * T;
                for (int t = 0; t < T; t++) target[row + t] += b * C[c + t];
            }
        });
    }

    /// <summary>target[f, t] += Σ_τ W[f, τ] · H[t − τ].</summary>
    private static void AddConvolution(float[] target, DrumTemplate template, float[] h, int F, int T)
    {
        var W = template.Current;
        int L = template.Length;
        Parallel.For(0, F, f =>
        {
            int row = f * T;
            for (int tau = 0; tau < L; tau++)
            {
                float w = W[f * L + tau];
                if (w == 0) continue;
                for (int t = tau; t < T; t++) target[row + t] += w * h[t - tau];
            }
        });
    }

    private static void Ratio(float[] ratio, float[] V, float[] lambda)
    {
        Parallel.For(0, V.Length / 4096 + 1, block =>
        {
            int end = Math.Min(V.Length, (block + 1) * 4096);
            for (int i = block * 4096; i < end; i++) ratio[i] = V[i] / lambda[i];
        });
    }

    /// <summary>H[t] ← H[t] · Σ_τ Σ_f W[f, τ] R[f, t + τ] / Σ W.</summary>
    private static void UpdateActivation(float[] h, DrumTemplate template, float[] ratio, int F, int T)
    {
        var W = template.Current;
        int L = template.Length;
        var numerator = new double[T];
        object gate = new();
        Parallel.For(0, L, () => new double[T], (tau, _, local) =>
        {
            for (int f = 0; f < F; f++)
            {
                float w = W[f * L + tau];
                if (w == 0) continue;
                int row = f * T;
                for (int t = 0; t + tau < T; t++) local[t] += w * ratio[row + t + tau];
            }
            return local;
        }, local => { lock (gate) for (int t = 0; t < T; t++) numerator[t] += local[t]; });

        double denominator = Math.Max(W.Sum(v => (double)v), Eps);
        for (int t = 0; t < T; t++) h[t] = (float)(h[t] * numerator[t] / denominator);
    }

    private static void UpdateGains(float[] C, float[] B, float[] ratio, int F, int T, int G)
    {
        Parallel.For(0, G, g =>
        {
            double columnSum = 0;
            for (int f = 0; f < F; f++) columnSum += B[f * G + g];
            for (int t = 0; t < T; t++)
            {
                double num = 0;
                for (int f = 0; f < F; f++) num += B[f * G + g] * ratio[f * T + t];
                C[g * T + t] = (float)(C[g * T + t] * num / (columnSum + Eps));
            }
        });
    }

    private static void UpdateBackground(float[] B, float[] C, float[] ratio, int F, int T, int G)
    {
        var rowSums = new double[G];
        for (int g = 0; g < G; g++)
            for (int t = 0; t < T; t++) rowSums[g] += C[g * T + t];
        Parallel.For(0, F, f =>
        {
            for (int g = 0; g < G; g++)
            {
                double num = 0;
                for (int t = 0; t < T; t++) num += ratio[f * T + t] * C[g * T + t];
                B[f * G + g] = (float)(B[f * G + g] * num / (rowSums[g] + Eps));
            }
        });
        NormaliseColumns(B, F, G);
    }

    /// <summary>W[f, τ] ← W[f, τ] · Σ_t R[f, t] H[t − τ] / Σ_t H[t − τ], renormalised, then pulled toward the prior.</summary>
    private static void UpdateTemplate(DrumTemplate template, float[] h, float[] ratio, int F, int T, double pull)
    {
        var W = template.Current;
        int L = template.Length;
        var updated = new float[W.Length];
        var hSuffix = new double[L];   // Σ_t H[t − τ] over valid t = Σ of H[0 .. T − τ)
        double total = h.Sum(v => (double)v);
        double tail = 0;
        for (int tau = 0; tau < L; tau++)
        {
            hSuffix[tau] = total - tail;
            tail += h[T - 1 - tau];
        }
        Parallel.For(0, F, f =>
        {
            int row = f * T;
            for (int tau = 0; tau < L; tau++)
            {
                double num = 0;
                for (int t = tau; t < T; t++) num += ratio[row + t] * h[t - tau];
                updated[f * L + tau] = (float)(W[f * L + tau] * num / (hSuffix[tau] + Eps));
            }
        });
        var adapted = DrumTemplate.Normalised(updated);
        for (int i = 0; i < adapted.Length; i++)
            adapted[i] = (float)(pull * template.Prior[i] + (1 - pull) * adapted[i]);
        template.Current = DrumTemplate.Normalised(adapted);
    }

    private static void NormaliseColumns(float[] B, int F, int G)
    {
        for (int g = 0; g < G; g++)
        {
            double sum = 0;
            for (int f = 0; f < F; f++) sum += B[f * G + g];
            for (int f = 0; f < F; f++) B[f * G + g] = (float)(B[f * G + g] / Math.Max(sum, Eps));
        }
    }
}
