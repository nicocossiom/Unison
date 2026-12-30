cbuffer Params : register(b0)
{
    uint dstW;
    uint dstH;
    float invDstW;
    float invDstH;
    float tapX;
    float tapY;
    uint multiTap;
    uint pad;
};

Texture2D<float4> srcTex : register(t0);
SamplerState linearClamp : register(s0);
RWTexture2D<unorm float> nv12Out : register(u0);

float3 SampleRgb(uint x, uint y)
{
    float2 uv = float2((x + 0.5f) * invDstW, (y + 0.5f) * invDstH);
    float3 result;
    if (multiTap != 0)
    {
        float3 c = srcTex.SampleLevel(linearClamp, uv + float2(-tapX, -tapY), 0).rgb;
        c += srcTex.SampleLevel(linearClamp, uv + float2(tapX, -tapY), 0).rgb;
        c += srcTex.SampleLevel(linearClamp, uv + float2(-tapX, tapY), 0).rgb;
        c += srcTex.SampleLevel(linearClamp, uv + float2(tapX, tapY), 0).rgb;
        result = c * 0.25f;
    }
    else
    {
        result = srcTex.SampleLevel(linearClamp, uv, 0).rgb;
    }
    return result;
}

float ToY(float3 rgb)
{
    float3 p = rgb * 255.0f;
    return (16.0f + (66.0f * p.r + 129.0f * p.g + 25.0f * p.b + 128.0f) * (1.0f / 256.0f)) * (1.0f / 255.0f);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint x = id.x * 2;
    uint y = id.y * 2;
    if (x >= dstW || y >= dstH)
        return;

    float3 c00 = SampleRgb(x, y);
    float3 c10 = SampleRgb(x + 1, y);
    float3 c01 = SampleRgb(x, y + 1);
    float3 c11 = SampleRgb(x + 1, y + 1);

    nv12Out[uint2(x, y)] = ToY(c00);
    nv12Out[uint2(x + 1, y)] = ToY(c10);
    nv12Out[uint2(x, y + 1)] = ToY(c01);
    nv12Out[uint2(x + 1, y + 1)] = ToY(c11);

    float3 avg = (c00 + c10 + c01 + c11) * (0.25f * 255.0f);
    float u = (128.0f + (-38.0f * avg.r - 74.0f * avg.g + 112.0f * avg.b + 128.0f) * (1.0f / 256.0f)) * (1.0f / 255.0f);
    float v = (128.0f + (112.0f * avg.r - 94.0f * avg.g - 18.0f * avg.b + 128.0f) * (1.0f / 256.0f)) * (1.0f / 255.0f);

    nv12Out[uint2(x, dstH + id.y)] = u;
    nv12Out[uint2(x + 1, dstH + id.y)] = v;
}
