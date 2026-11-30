using ComputeSharp;
using ComputeSharp.D2D1;

namespace Starshot.Features.Recording;

/// <summary>
/// scRGB linear (1.0 = 80 nits) → BT2020 → PQ(10000 nits) → R10G10B10A2 packed into 4 output bytes.
/// The R8G8B8A8 target stores the returned bytes verbatim (x2bgr10le in ffmpeg terms):
/// 32-bit LE word = X(2 msb) | B(10) | G(10) | R(10 lsb).
/// </summary>
[D2DInputCount(1)]
[D2DInputSimple(0)]
[D2DShaderProfile(D2D1ShaderProfile.PixelShader50)]
[D2DGeneratedPixelShaderDescriptor]
internal readonly partial struct ScRgbToPq10PackShader : ID2D1PixelShader
{
    const float c1 = 107f / 128f;
    const float c2 = 2413f / 128f;
    const float c3 = 2392f / 128f;
    const float m = 2523f / 32f;
    const float n = 1305f / 8192f;

    public float4 Execute()
    {
        float4 color = D2D.GetInput(0);

        // BT709 → BT2020（与 ScRGBToHDR10Effect.BT709ToBT2020ColorMatrix 同系数，行向量形式）
        float3 rgb = new(
            0.6284037f * color.R + 0.3298326f * color.G + 0.0433918f * color.B,
            0.0644736f * color.R + 0.9171785f * color.G + 0.0110605f * color.B,
            0.0164828f * color.R + 0.0880559f * color.G + 0.8955600f * color.B
        );
        rgb = Hlsl.Max(rgb, 0f);

        // PQ OETF，与 PQOETFShader 同常数（maxLevel = 125）
        float3 x = rgb / 125f;
        float3 v1 = c1 + c2 * Hlsl.Pow(x, n);
        float3 v2 = 1f + c3 * Hlsl.Pow(x, n);
        float3 v = Hlsl.Saturate(Hlsl.Pow(v1 / v2, m));

        float3 q = Hlsl.Floor(v * 1023f + 0.5f);
        float r = q.X;
        float g = q.Y;
        float b = q.Z;

        float b0 = Hlsl.Fmod(r, 256f);
        float b1 = Hlsl.Floor(r / 256f) + Hlsl.Fmod(g, 64f) * 4f;
        float b2 = Hlsl.Floor(g / 64f) + Hlsl.Fmod(b, 16f) * 16f;
        float b3 = Hlsl.Floor(b / 16f) + 192f;
        return new float4(b0, b1, b2, b3) / 255f;
    }
}
