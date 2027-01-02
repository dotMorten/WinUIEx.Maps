namespace WinUIEx.Maps.Rendering;

internal static class MapSplatShaders
{
    internal const string Vertex = """
cbuffer SplatConstants : register(b0)
{
    row_major float4x4 Reprojection;
    float4 ClipScale;
};

struct PixelInput
{
    float4 Position : SV_POSITION;
    float2 Sigma : TEXCOORD0;
    nointerpolation float4 Color : COLOR;
};

PixelInput main(float2 corner : POSITION, float2 center : TEXCOORD0,
    float4 screen : TEXCOORD1, float4 color : COLOR, float4 depthData : TEXCOORD2)
{
    PixelInput output;
    output.Sigma = (corner - 0.5) * 6;
    output.Color = saturate(color);
    output.Position = float4(0, 0, -1, 1);
    float depth = depthData.w;
    float xx = screen.x, xy = screen.y, yy = screen.z;
    if (depth != 0)
    {
        float3 projected = mul(float4(center * depth, depth, 1), Reprojection).xyz;
        if (!(depth > 1 && projected.z > 1 && all(isfinite(projected))))
            return output;
        float3x3 covariance = float3x3(xx, xy, depthData.x,
                                       xy, yy, depthData.y,
                                       depthData.xyz);
        // The third input is fractional depth change along the old camera ray.
        // Translation moves its origin but does not change its direction.
        float3 dx = depth * Reprojection[0].xyz;
        float3 dy = depth * Reprojection[1].xyz;
        float3 dz = projected - Reprojection[3].xyz;
        float3 jz = float3(dx.z, dy.z, dz.z);
        float clearance = projected.z - 1;
        if (!(clearance * clearance > 9 * dot(jz, mul(covariance, jz))))
            return output;

        center = projected.xy / projected.z;
        float3 jx = (float3(dx.x, dy.x, dz.x) - center.x * jz) / projected.z;
        float3 jy = (float3(dx.y, dy.y, dz.y) - center.y * jz) / projected.z;
        float3 cx = mul(covariance, jx);
        xx = dot(jx, cx);
        xy = dot(jy, cx);
        yy = dot(jy, mul(covariance, jy));
    }

    // Filter in the current viewport, never in the old camera's image plane.
    float unfiltered = xx * yy - xy * xy;
    xx += abs(screen.w);
    yy += abs(screen.w);
    float det = xx * yy - xy * xy;
    if (!(xx > 0 && det > 0))
        return output;
    if (screen.w < 0)
        output.Color.a *= sqrt(saturate(unfiltered / det));
    if (depth != 0)
    {
        float majorSquared = 0.5 * (xx + yy + sqrt((xx - yy) * (xx - yy) + 4 * xy * xy));
        float area = sqrt(det);
        if (!(majorSquared > 0 && majorSquared <= ClipScale.z && majorSquared <= 128 * area))
            return output;
    }
    float sx = sqrt(xx);
    float4 axes = float4(sx, xy / sx, 0, sqrt(det / xx));
    float2 offset = axes.xy * output.Sigma.x + axes.zw * output.Sigma.y;
    output.Position = float4((center + offset) * ClipScale.xy + float2(-1, 1), 0, 1);
    return output;
}
""";

    internal const string Pixel = """
float4 main(float4 position : SV_POSITION, float2 sigma : TEXCOORD0,
    nointerpolation float4 color : COLOR) : SV_TARGET
{
    float radiusSquared = dot(sigma, sigma);
    clip(9 - radiusSquared);
    float alpha = color.a * exp(-0.5 * radiusSquared);
    return float4(color.rgb * alpha, alpha);
}
""";

    internal const string Composite = """
cbuffer TileConstants : register(b0)
{
    float4 Opacity : packoffset(c3);
};
Texture2D Layer : register(t0);

float4 main(float4 position : SV_POSITION) : SV_TARGET
{
    float4 color = Layer.Load(int3(position.xy, 0));
    if (Opacity.y > 0 && color.a > 0)
    {
        float3 rgb = saturate(color.rgb / color.a);
        float3 encoded = rgb <= 0.0031308 ? rgb * 12.92 : 1.055 * pow(rgb, 1.0 / 2.4) - 0.055;
        color.rgb = encoded * color.a;
    }
    color.rgb = lerp(0.5 * color.aaa, color.rgb, Opacity.z);
    return color * Opacity.x;
}
""";
}
