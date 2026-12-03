#ifndef CURSOR_MOTION_BLUR_FS
#define CURSOR_MOTION_BLUR_FS

#include "sh_Utils.h"

layout(location = 1) in lowp vec4 v_Colour;
layout(location = 2) in highp vec2 v_TexCoord;
layout(location = 3) in mediump vec4 v_TexRect;

layout(std140, set = 0, binding = 0) uniform m_CursorMotionBlurParameters
{
    highp vec4 g_BlurRect;      // (left, top, width, height) in screen space of the drawn quad
    highp vec4 g_CursorParams;  // (halfWidth, halfHeight, pointCount, maxSubSteps)
    highp vec4 g_KernelParams;  // (headMix, headDecay, tailExponent, pixelStep)
    highp vec4 g_StyleParams;   // (streakRichness, 0, 0, 0)
    highp vec4 g_Points[32];    // (screenX, screenY, tau, 0) where tau=0 is exact live tip, tau=1 is oldest
};

layout(set = 1, binding = 0) uniform lowp texture2D m_Texture;
layout(set = 1, binding = 1) uniform lowp sampler m_Sampler;

layout(location = 0) out vec4 o_Colour;

highp float shutterCdf(highp float tau)
{
    highp float t = clamp(tau, 0.0, 1.0);
    highp float headMix = g_KernelParams.x;
    highp float headDecay = max(g_KernelParams.y, 0.01);
    highp float tailExp = max(g_KernelParams.z, 0.01);

    highp float invHeadNorm = 1.0 / max(1.0 - exp(-1.0 / headDecay), 1e-5);
    highp float headCdf = (1.0 - exp(-t / headDecay)) * invHeadNorm;
    highp float tailCdf = 1.0 - pow(max(1.0 - t, 0.0), 1.0 + tailExp);
    return mix(tailCdf, headCdf, headMix);
}

void main(void)
{
    highp vec2 texSpan = max(v_TexRect.zw - v_TexRect.xy, vec2(1e-6));
    highp vec2 quadUv = (v_TexCoord - v_TexRect.xy) / texSpan;
    highp vec2 fragPos = g_BlurRect.xy + quadUv * g_BlurRect.zw;

    highp vec2 halfSize = max(g_CursorParams.xy, vec2(1.0));
    highp vec2 invFullSize = 0.5 / halfSize;
    int pointCount = int(g_CursorParams.z + 0.5);
    int segCount = max(pointCount - 1, 0);
    int maxSubSteps = int(g_CursorParams.w + 0.5);
    highp float pixelStep = max(g_KernelParams.w, 0.5);

    highp vec4 accum = vec4(0.0);

    for (int s = 0; s < 31; s++)
    {
        if (s >= segCount)
            break;

        highp vec4 p0 = g_Points[s];
        highp vec4 p1 = g_Points[s + 1];

        highp vec2 a = p0.xy;
        highp vec2 b = p1.xy;
        highp vec2 d = b - a;
        highp vec2 o = fragPos - a;

        highp float uMinX = 0.0;
        highp float uMaxX = 1.0;

        if (abs(d.x) < 1e-4)
        {
            if (abs(o.x) > halfSize.x)
                continue;
        }
        else
        {
            highp float invDx = 1.0 / d.x;
            highp float t0 = (o.x - halfSize.x) * invDx;
            highp float t1 = (o.x + halfSize.x) * invDx;
            uMinX = min(t0, t1);
            uMaxX = max(t0, t1);
        }

        highp float uMinY = 0.0;
        highp float uMaxY = 1.0;

        if (abs(d.y) < 1e-4)
        {
            if (abs(o.y) > halfSize.y)
                continue;
        }
        else
        {
            highp float invDy = 1.0 / d.y;
            highp float t0 = (o.y - halfSize.y) * invDy;
            highp float t1 = (o.y + halfSize.y) * invDy;
            uMinY = min(t0, t1);
            uMaxY = max(t0, t1);
        }

        highp float uMin = max(0.0, max(uMinX, uMinY));
        highp float uMax = min(1.0, min(uMaxX, uMaxY));

        if (uMin >= uMax)
            continue;

        highp float overlapLen = (uMax - uMin) * length(d);
        int steps = (overlapLen < 1e-3) ? 1 : clamp(int(ceil(overlapLen / pixelStep)), 1, maxSubSteps);
        highp float du = (uMax - uMin) / float(steps);

        for (int k = 0; k < 48; k++)
        {
            if (k >= steps)
                break;

            highp float u0 = uMin + float(k) * du;
            highp float u1 = u0 + du;
            highp float uMid = 0.5 * (u0 + u1);

            highp float tau0 = mix(p0.z, p1.z, u0);
            highp float tau1 = mix(p0.z, p1.z, u1);
            highp float w = max(shutterCdf(tau1) - shutterCdf(tau0), 0.0);

            highp vec2 localUv = (o - uMid * d) * invFullSize + vec2(0.5);

            if (localUv.x >= 0.0 && localUv.x <= 1.0 && localUv.y >= 0.0 && localUv.y <= 1.0)
            {
                highp vec2 sampleUv = mix(v_TexRect.xy, v_TexRect.zw, localUv);
                accum += textureLod(sampler2D(m_Texture, m_Sampler), sampleUv, 0.0) * w;
            }
        }
    }

    highp float richness = max(g_StyleParams.x, 0.0);
    if (richness > 0.0 && accum.a > 1e-5)
    {
        highp float boost = 1.0 + richness * (1.0 - clamp(accum.a, 0.0, 1.0));
        highp float targetA = min(accum.a * boost, 1.0);
        highp float scale = targetA / accum.a;
        accum = vec4(accum.rgb * scale, targetA);
    }

    o_Colour = vec4(accum.rgb * v_Colour.rgb * v_Colour.a, accum.a * v_Colour.a);
}

#endif
