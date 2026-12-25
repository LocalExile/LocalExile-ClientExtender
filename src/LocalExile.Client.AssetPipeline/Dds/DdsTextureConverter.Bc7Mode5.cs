using System.Buffers.Binary;

namespace LocalExile.Client.AssetPipeline.Dds;

// BC7 mode 5: one index set for colour and a separate one for alpha, with a rotation that can move any channel into the
// alpha slot. Mode 6 ties all four channels to one line, which shows as 4x4 blocks on normal and roughness maps.
public static partial class DdsTextureConverter
{
    private static readonly int[] Bc7Mode5Weights = [0, 21, 43, 64];

    /// <summary>Overwrites <paramref name="dst16"/> when some mode 5 rotation beats <paramref name="errorToBeat"/>.</summary>
    private static void TryCompressBc7Mode5Block(ReadOnlySpan<byte> rgba64, long errorToBeat, Span<byte> dst16)
    {
        Span<byte> rotated = stackalloc byte[64];
        Span<int> color0 = stackalloc int[3];
        Span<int> color1 = stackalloc int[3];
        Span<int> colorIndices = stackalloc int[16];
        Span<int> alpha0 = stackalloc int[1];
        Span<int> alpha1 = stackalloc int[1];
        Span<int> alphaIndices = stackalloc int[16];

        for (int rotation = 0; rotation < 4; rotation++)
        {
            rgba64.CopyTo(rotated);
            if (rotation != 0)
            {
                for (int o = 0; o < 64; o += 4)
                {
                    (rotated[o + rotation - 1], rotated[o + 3]) = (rotated[o + 3], rotated[o + rotation - 1]);
                }
            }

            long error = FitBc7Mode5(rotated, 0, color0, color1, colorIndices);
            if (error >= errorToBeat) continue;
            error += FitBc7Mode5(rotated, 3, alpha0, alpha1, alphaIndices);
            if (error >= errorToBeat) continue;

            errorToBeat = error;
            WriteBc7Mode5Block(rotation, color0, color1, colorIndices, alpha0, alpha1, alphaIndices, dst16);
        }
    }

    /// <summary>
    /// Fits the endpoints of channels <c>first .. first + endpoint0.Length</c>: three 7-bit colour channels or the one
    /// 8-bit alpha channel. Returns the squared error of the best fit found.
    /// </summary>
    private static long FitBc7Mode5(
        ReadOnlySpan<byte> rgba64, int first, Span<int> endpoint0, Span<int> endpoint1, Span<int> indices)
    {
        int channels = endpoint0.Length;
        Span<float> mean = stackalloc float[3];
        Span<float> axis = stackalloc float[3];
        Span<float> low = stackalloc float[3];
        Span<float> high = stackalloc float[3];
        for (int c = 0; c < channels; c++)
        {
            int min = 255, max = 0, sum = 0;
            for (int p = 0; p < 16; p++)
            {
                int value = rgba64[(p * 4) + first + c];
                min = Math.Min(min, value);
                max = Math.Max(max, value);
                sum += value;
            }

            mean[c] = sum / 16f;
            axis[c] = max - min;
            low[c] = min;
            high[c] = max;
        }

        // Several channels: start from the principal axis, which follows anti-correlated channels.
        if (channels > 1)
        {
            Span<float> next = stackalloc float[3];
            for (int iteration = 0; iteration < 4; iteration++)
            {
                next.Clear();
                for (int p = 0; p < 16; p++)
                {
                    float dot = 0;
                    for (int c = 0; c < channels; c++) dot += (rgba64[(p * 4) + first + c] - mean[c]) * axis[c];
                    for (int c = 0; c < channels; c++) next[c] += (rgba64[(p * 4) + first + c] - mean[c]) * dot;
                }

                float length = MathF.Sqrt((next[0] * next[0]) + (next[1] * next[1]) + (next[2] * next[2]));
                if (length < 1e-5f) break;
                for (int c = 0; c < channels; c++) axis[c] = next[c] / length;
            }

            float axisLength = MathF.Sqrt((axis[0] * axis[0]) + (axis[1] * axis[1]) + (axis[2] * axis[2]));
            if (axisLength > 1e-5f)
            {
                float minimum = float.PositiveInfinity, maximum = float.NegativeInfinity;
                for (int p = 0; p < 16; p++)
                {
                    float projection = 0;
                    for (int c = 0; c < channels; c++)
                    {
                        projection += (rgba64[(p * 4) + first + c] - mean[c]) * (axis[c] / axisLength);
                    }

                    minimum = MathF.Min(minimum, projection);
                    maximum = MathF.Max(maximum, projection);
                }

                for (int c = 0; c < channels; c++)
                {
                    low[c] = mean[c] + (axis[c] / axisLength * minimum);
                    high[c] = mean[c] + (axis[c] / axisLength * maximum);
                }
            }
        }

        long best = long.MaxValue;
        Span<int> q0 = stackalloc int[3];
        Span<int> q1 = stackalloc int[3];
        Span<int> trial = stackalloc int[16];
        for (int iteration = 0; iteration < 3; iteration++)
        {
            for (int c = 0; c < channels; c++)
            {
                q0[c] = QuantizeBc7Mode5Endpoint(low[c], channels);
                q1[c] = QuantizeBc7Mode5Endpoint(high[c], channels);
            }

            long total = 0;
            for (int p = 0; p < 16; p++)
            {
                int bestError = int.MaxValue;
                for (int k = 0; k < 4; k++)
                {
                    int w = Bc7Mode5Weights[k];
                    int error = 0;
                    for (int c = 0; c < channels; c++)
                    {
                        int e0 = ExpandBc7Mode5Endpoint(q0[c], channels);
                        int e1 = ExpandBc7Mode5Endpoint(q1[c], channels);
                        int delta = rgba64[(p * 4) + first + c] - (((e0 * (64 - w)) + (e1 * w) + 32) >> 6);
                        error += delta * delta;
                    }

                    if (error < bestError)
                    {
                        bestError = error;
                        trial[p] = k;
                    }
                }

                total += bestError;
            }

            if (total < best)
            {
                best = total;
                q0[..channels].CopyTo(endpoint0);
                q1[..channels].CopyTo(endpoint1);
                trial.CopyTo(indices);
            }

            // Least-squares endpoints for the indices just chosen.
            float aa = 0, ab = 0, bb = 0;
            for (int p = 0; p < 16; p++)
            {
                float w = Bc7Mode5Weights[trial[p]] / 64f;
                aa += (1 - w) * (1 - w);
                ab += w * (1 - w);
                bb += w * w;
            }

            float determinant = (aa * bb) - (ab * ab);
            if (MathF.Abs(determinant) < 1e-6f) break;
            for (int c = 0; c < channels; c++)
            {
                float x = 0, y = 0;
                for (int p = 0; p < 16; p++)
                {
                    float w = Bc7Mode5Weights[trial[p]] / 64f;
                    x += (1 - w) * rgba64[(p * 4) + first + c];
                    y += w * rgba64[(p * 4) + first + c];
                }

                low[c] = Math.Clamp(((x * bb) - (y * ab)) / determinant, 0f, 255f);
                high[c] = Math.Clamp(((y * aa) - (x * ab)) / determinant, 0f, 255f);
            }
        }

        return best;
    }

    private static int QuantizeBc7Mode5Endpoint(float value, int channels) => channels == 1
        ? Math.Clamp((int)MathF.Round(value), 0, 255)
        : Math.Clamp((int)MathF.Round(value * 127f / 255f), 0, 127);

    private static int ExpandBc7Mode5Endpoint(int quantized, int channels) =>
        channels == 1 ? quantized : (quantized << 1) | (quantized >> 6);

    private static void WriteBc7Mode5Block(
        int rotation,
        Span<int> color0, Span<int> color1, Span<int> colorIndices,
        Span<int> alpha0, Span<int> alpha1, Span<int> alphaIndices,
        Span<byte> dst16)
    {
        // Each index set's first texel has an implicit zero high bit: swap the endpoints when it would be set.
        if (colorIndices[0] >= 2)
        {
            for (int c = 0; c < 3; c++) (color0[c], color1[c]) = (color1[c], color0[c]);
            for (int p = 0; p < 16; p++) colorIndices[p] = 3 - colorIndices[p];
        }

        if (alphaIndices[0] >= 2)
        {
            (alpha0[0], alpha1[0]) = (alpha1[0], alpha0[0]);
            for (int p = 0; p < 16; p++) alphaIndices[p] = 3 - alphaIndices[p];
        }

        UInt128 block = 0;
        int position = 0;
        void Put(int value, int bits)
        {
            block |= (UInt128)(uint)value << position;
            position += bits;
        }

        Put(0x20, 6);
        Put(rotation, 2);
        for (int c = 0; c < 3; c++)
        {
            Put(color0[c], 7);
            Put(color1[c], 7);
        }

        Put(alpha0[0], 8);
        Put(alpha1[0], 8);
        for (int p = 0; p < 16; p++) Put(colorIndices[p], p == 0 ? 1 : 2);
        for (int p = 0; p < 16; p++) Put(alphaIndices[p], p == 0 ? 1 : 2);

        BinaryPrimitives.WriteUInt64LittleEndian(dst16[..8], (ulong)block);
        BinaryPrimitives.WriteUInt64LittleEndian(dst16.Slice(8, 8), (ulong)(block >> 64));
    }
}
