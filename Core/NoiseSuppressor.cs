using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// Streaming spectral reduction. Two overlapping sine windows sum to unity
// after synthesis. Hop = 3.33 ms at 48 kHz, six hops per network frame.
internal abstract class SpectralFilter
{
    internal const int Hop = Samples / 6;
    protected const int Size = 512, Bins = Size / 2 + 1;
    private static readonly float[] Window = new float[2 * Hop];
    private static readonly float[] Cos = new float[Size / 2], Sin = new float[Size / 2];
    private static readonly int[] Reverse = new int[Size];
    private readonly float[] previous = new float[Hop], tail = new float[Hop];
    protected readonly float[] real = new float[Size], imag = new float[Size];
    protected readonly float[] gain = new float[Bins];


    static SpectralFilter()
    {
        for (int i = 0; i < Window.Length; ++i)
            Window[i] = MathF.Sin(MathF.PI * (i + 0.5f) / Window.Length);
        for (int i = 0; i < Size / 2; ++i) {
            Cos[i] = MathF.Cos(MathF.Tau * i / Size);
            Sin[i] = MathF.Sin(MathF.Tau * i / Size);
        }
        for (int i = 1; i < Size; ++i)
            Reverse[i] = (Reverse[i / 2] >> 1) | ((i & 1) * (Size / 2));
    }

    protected SpectralFilter() => Array.Fill(gain, 1f);

    public void Process(float[] pcm)
    {
        for (int offset = 0; offset < Samples; offset += Hop) {
            for (int i = 0; i < Hop; ++i) {
                real[i] = previous[i] * Window[i];
                previous[i] = pcm[offset + i];
                real[Hop + i] = previous[i] * Window[Hop + i];
            }
            Array.Clear(real, Hop * 2, Size - Hop * 2);
            Array.Clear(imag);
            Transform(false);
            UpdateMask();
            for (int k = 0; k < Size; ++k) {
                int bin = Math.Min(k, Size - k);
                float g = bin == 0 || bin == Bins - 1 ? gain[bin] :
                    (gain[bin - 1] + 2 * gain[bin] + gain[bin + 1]) * 0.25f;
                real[k] *= g;
                imag[k] *= g;
            }
            Transform(true);
            for (int i = 0; i < Hop; ++i) {
                pcm[offset + i] = tail[i] + real[i] * Window[i] / Size;
                tail[i] = real[i + Hop] * Window[i + Hop] / Size;
            }
        }
    }

    protected abstract void UpdateMask();

    private void Transform(bool inverse)
    {
        for (int i = 0; i < Size; i++) {
            int j = Reverse[i];
            if (j <= i)
                continue;
            (real[i], real[j]) = (real[j], real[i]);
            (imag[i], imag[j]) = (imag[j], imag[i]);
        }
        for (int half = 1; half < Size; half *= 2) {
            int stride = Size / (2 * half);
            for (int start = 0; start < Size; start += half * 2) {
                for (int j = 0; j < half; j++) {
                    int a = start + j, b = a + half;
                    float c = Cos[j * stride], s = inverse ? Sin[j * stride] : -Sin[j * stride];
                    float r = c * real[b] - s * imag[b];
                    float im = c * imag[b] + s * real[b];
                    real[b] = real[a] - r;
                    imag[b] = imag[a] - im;
                    real[a] += r;
                    imag[a] += im;
                }
            }
        }
    }
}

internal sealed class NoiseSuppressor : SpectralFilter
{
    private readonly float[] power = new float[Bins], noise = new float[Bins];
    private readonly float[] minimum = new float[Bins], lastMinimum = new float[Bins];
    private int count;

    public NoiseSuppressor()
    {
        Array.Fill(lastMinimum, float.MaxValue);
        Array.Fill(minimum, float.MaxValue);
    }

    protected override void UpdateMask()
    {
        // Estimate stationary noise from the minima of smoothed bin energy
        // over adjoining 300 ms windows. Don't learn a loud first word as noise.
        for (int k = 0; k < Bins; ++k) {
            float energy = real[k] * real[k] + imag[k] * imag[k];
            power[k] += 0.12f * (energy - power[k]);
            if (count < 12) {
                noise[k] = Math.Min(power[k], 0.0016f);
            }
            else {
                minimum[k] = Math.Min(minimum[k], power[k]);
                // Bound the learned floor so that sustained voiced harmonics
                // cannot be classified as arbitrarily loud background noise.
                float floor = Math.Min(0.35f, Math.Min(minimum[k], lastMinimum[k]) * 1.6f);
                noise[k] += (floor - noise[k]) * (floor < noise[k] ? 0.14f : 0.025f);
            }
            float ratio = noise[k] / (power[k] + 1e-10f);
            float mask = MathF.Sqrt(Math.Clamp(1 - 1.25f * ratio, 0.0256f, 1f));
            gain[k] += (mask - gain[k]) * (mask > gain[k] ? 0.75f : 0.16f);
        }
        if (++count % 90 == 0) {
            Array.Copy(minimum, lastMinimum, Bins);
            Array.Fill(minimum, float.MaxValue);
        }
    }
}
