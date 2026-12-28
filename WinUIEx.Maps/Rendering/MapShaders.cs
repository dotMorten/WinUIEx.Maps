using Windows.Win32.Graphics.Direct3D;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

/// <summary>
/// Contains the embedded HLSL programs used for transformed raster quads and instanced map
/// icons.
/// </summary>
/// <remarks>
/// Raster shaders consume per-tile transform, opacity, and alpha-mode constants.
/// Icon shaders consume per-instance transforms and layer opacity with
/// premultiplied-alpha textures. Device-resource creation compiles these sources and owns the
/// resulting shader objects; <see cref="Validate"/> provides compilation-only verification.
/// </remarks>
internal static class MapShaders
{
    private const string TileConstants = """
cbuffer TileConstants : register(b0)
{
    float4 Transform;
    float4 Rotation;
    float4 Pitch;
    float4 Opacity;
    float4 TextureTransform;
};
""";

    internal const string Vertex = TileConstants + """

struct VertexInput
{
    float2 Position : POSITION;
    float2 TexCoord : TEXCOORD0;
};

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD0;
};

PixelInput main(VertexInput input)
{
    PixelInput output;
    float2 position = float2(
        input.Position.x * Transform.x + Transform.z,
        input.Position.y * Transform.y + Transform.w);
    float2 rotated = float2(
        position.x * Rotation.x + position.y * Rotation.y,
        position.x * Rotation.z + position.y * Rotation.w);
    output.Position = float4(
        rotated.x * Pitch.z,
        rotated.y * Pitch.x * Pitch.z,
        0.0f,
        Pitch.z + rotated.y * Pitch.w * Pitch.y);
    output.TexCoord = input.TexCoord * TextureTransform.xy + TextureTransform.zw;
    return output;
}
""";

    internal const string Pixel = TileConstants + """

Texture2D TileTexture : register(t0);
SamplerState TileSampler : register(s0);

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD0;
};

float4 main(PixelInput input) : SV_TARGET
{
    float4 color = TileTexture.Sample(TileSampler, input.TexCoord);
    return float4(color.rgb * lerp(1.0f, Opacity.x, Opacity.y), color.a * Opacity.x);
}
""";

    internal const string IconVertex = TileConstants + """
struct VertexInput
{
    float2 Position : POSITION;
    float2 TexCoord : TEXCOORD0;
    float4 Transform : TRANSFORM;
    float4 Offset : OFFSET;
};

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD0;
    nointerpolation uint TextureIndex : TEXCOORD1;
};

PixelInput main(VertexInput input)
{
    PixelInput output;
    float2 local = input.Position - float2(0.5f, 0.5f);
    output.Position = float4(
        local.x * input.Transform.x +
            local.y * input.Transform.z + input.Offset.x,
        local.x * input.Transform.y +
            local.y * input.Transform.w + input.Offset.y,
        0.0f, 1.0f - local.y * input.Offset.w);
    output.Position.xy += Transform.zw * output.Position.w;
    output.TexCoord = input.TexCoord;
    output.TextureIndex = (uint)input.Offset.z;
    return output;
}
""";

    internal const int MapIconTextureSlots = 16;

    // Shader model 4 requires constant resource indices, even for an array of textures.
    internal static readonly string MapIconPixel = TileConstants + $$"""
Texture2D Icons[{{MapIconTextureSlots}}] : register(t0);
SamplerState IconSampler : register(s0);

float4 main(float4 position : SV_POSITION, float2 uv : TEXCOORD0,
    nointerpolation uint textureIndex : TEXCOORD1) : SV_TARGET
{
    [unroll]
    for (uint i = 0; i < {{MapIconTextureSlots}}; i++)
    {
        if (textureIndex == i)
            return Icons[i].SampleLevel(IconSampler, uv, 0) * Opacity.x;
    }
    return 0;
}
""";

    internal const string IconPixel = TileConstants + """

Texture2D IconTexture : register(t0);
SamplerState IconSampler : register(s0);

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD0;
};

float4 main(PixelInput input) : SV_TARGET
{
    float4 sampled = IconTexture.Sample(IconSampler, input.TexCoord);
    float4 tinted = float4(
        Rotation.rgb * sampled.a,
        Rotation.a * sampled.a);
    float4 ordinary = sampled * Rotation.a;
    return lerp(ordinary, tinted, Opacity.y) * Opacity.x;
}
""";

    internal const string GlyphPixel = TileConstants + """

Texture2D GlyphTexture : register(t0);
SamplerState GlyphSampler : register(s0);

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD0;
};

float4 main(PixelInput input) : SV_TARGET
{
    if (Opacity.w < 0)
    {
        float distance = length(input.TexCoord - 0.5f);
        float smoothing = max(0.5f * fwidth(distance), -Opacity.w - 1.0f);
        smoothing = max(smoothing, 0.000001f);
        float fillCoverage = Opacity.y > 0 ? 1.0f - smoothstep(
            Opacity.y - smoothing, Opacity.y + smoothing, distance) : 0;
        float outerCoverage = 1.0f - smoothstep(
            Opacity.z - smoothing, Opacity.z + smoothing, distance);
        return (Rotation * fillCoverage +
            Pitch * max(outerCoverage - fillCoverage, 0.0f)) * Opacity.x;
    }
    float distance = GlyphTexture.Sample(GlyphSampler, input.TexCoord).r;
    // fwidth spans a whole pixel; smoothstep takes the half-width on either side.
    float smoothing = max(0.5f * fwidth(distance), 1.0f / 64.0f);
    float fillCoverage = smoothstep(
        0.75f - smoothing,
        0.75f + smoothing,
        distance);
    float4 fill = Rotation * fillCoverage * Opacity.x;
    if (Opacity.w > 0.5f)
    {
        float haloSmoothing = smoothing + Opacity.z;
        float haloCoverage = smoothstep(
            0.75f - Opacity.y - haloSmoothing,
            0.75f - Opacity.y + haloSmoothing,
            distance);
        float4 halo = Pitch * haloCoverage * (1.0f - fillCoverage) * Opacity.x;
        // Compensate for the later fill's source-over blend, preserving opacity and antialiasing.
        return halo / max(1.0f - fill.a, 0.000001f);
    }
    return fill;
}
""";

    private const string GeometryConstants = """
cbuffer GeometryConstants : register(b0)
{
    float4 Transform;
    float4 Color;
    float4 ProjectiveX;
    float4 ProjectiveY;
};
""";

    // Offscreen experiment only: one exact capsule per existing instanced symbol quad.
    // This isolates coverage cost without adding boundary attributes to production meshes.
    internal static string CoveragePrototypePixel(bool analytic, bool polygon) => TileConstants +
        (analytic ? "\n#define ANALYTIC 1\n" : "\n#define ANALYTIC 0\n") +
        (polygon ? "#define POLYGON 1\n" : "#define POLYGON 0\n") + """
struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 TexCoord : TEXCOORD0;
};

float4 main(PixelInput input) : SV_TARGET
{
#if POLYGON
    float2 centered = input.TexCoord - 0.5f;
    float2 rotated = float2(
        0.8660254f * centered.x + 0.5f * centered.y,
        -0.5f * centered.x + 0.8660254f * centered.y);
    float2 q = abs(rotated) - float2(0.3f, 0.2f);
    float distance = -(length(max(q, 0.0f)) + min(max(q.x, q.y), 0.0f));
#else
    float2 start = float2(0.2f, 0.25f);
    float2 segment = float2(0.6f, 0.5f);
    float2 relative = input.TexCoord - start;
    float t = saturate(dot(relative, segment) / dot(segment, segment));
    float distance = 0.025f - length(relative - t * segment);
#endif
#if ANALYTIC
    float coverage = saturate(0.5f + distance / max(fwidth(distance), 0.000001f));
#else
    float coverage = step(0.0f, distance);
#endif
    return Rotation * coverage * Opacity.x;
}
""";

    internal const string GeometryVertex = GeometryConstants + """

struct VertexInput
{
    float2 Position : POSITION;
    float2 Coverage : TEXCOORD;
};

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 Coverage : TEXCOORD;
};

PixelInput main(VertexInput input)
{
    float2 centered = input.Position - Transform.zw;
    float denominator =
        ProjectiveX.w * centered.x +
        ProjectiveY.w * centered.y +
        1.0f;
    float2 projected = float2(
        dot(ProjectiveX.xyz, float3(centered, 1.0f)),
        dot(ProjectiveY.xyz, float3(centered, 1.0f))) / denominator;
    PixelInput output;
    output.Position = float4(
        projected.x * Transform.x,
        projected.y * Transform.y,
        0.0f,
        1.0f);
    output.Coverage = input.Coverage;
    return output;
}
""";

    internal const string GeometryPixel = GeometryConstants + """

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 Coverage : TEXCOORD;
};

float4 main(PixelInput input) : SV_TARGET
{
    float coverage = input.Coverage.y > 0
        ? saturate(0.5f + input.Coverage.x / max(fwidth(input.Coverage.x), 0.0001f))
        : 1.0f;
    return Color * coverage;
}
""";

    /// <summary>
    /// Compiles every embedded shader and releases the resulting blobs after verifying shader
    /// source validity.
    /// </summary>
    internal static void Validate()
    {
        IntPtr vertex = CompileShader(Vertex, "main", "vs_4_0");
        IntPtr iconVertex = CompileShader(IconVertex, "main", "vs_4_0");
        IntPtr geometryVertex = CompileShader(GeometryVertex, "main", "vs_4_0");
        IntPtr pixel = CompileShader(Pixel, "main", "ps_4_0");
        IntPtr iconPixel = CompileShader(IconPixel, "main", "ps_4_0");
        IntPtr mapIconPixel = CompileShader(MapIconPixel, "main", "ps_4_0");
        IntPtr glyphPixel = CompileShader(GlyphPixel, "main", "ps_4_0");
        IntPtr geometryPixel = CompileShader(GeometryPixel, "main", "ps_4_0");
        ReleasePointer(ref geometryPixel);
        ReleasePointer(ref glyphPixel);
        ReleasePointer(ref iconPixel);
        ReleasePointer(ref mapIconPixel);
        ReleasePointer(ref pixel);
        ReleasePointer(ref geometryVertex);
        ReleasePointer(ref iconVertex);
        ReleasePointer(ref vertex);
    }
}
