// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Effects;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Shaders.Types;
using osu.Game.Configuration;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Graphics.Cursor
{
    /// <summary>
    /// Fixed-capacity ring-buffer trajectory builder that resamples high-frequency cursor
    /// samples into a smooth Centripetal Catmull-Rom path anchored at the exact live tip (tau = 0).
    /// </summary>
    public sealed class CursorMotionBlurTrajectory
    {
        public const int MAX_SAMPLES = 512;
        public const int MAX_PATH_POINTS = 32;

        private readonly Sample[] samples = new Sample[MAX_SAMPLES];
        private int head;
        private int count;

        public int Count => count;

        public void Clear()
        {
            head = 0;
            count = 0;
        }

        public void Record(Vector2 position, double timeMs, double maxGapMs)
        {
            if (count > 0)
            {
                int lastIdx = (head - 1 + MAX_SAMPLES) % MAX_SAMPLES;
                Sample last = samples[lastIdx];
                double dt = timeMs - last.TimeMs;

                if (dt < 0 || dt > maxGapMs)
                {
                    Clear();
                }
                else if (dt < 0.2 && Vector2.DistanceSquared(position, last.Position) < 0.16f)
                {
                    samples[lastIdx] = new Sample(position, timeMs);
                    return;
                }
            }

            samples[head] = new Sample(position, timeMs);
            head = (head + 1) % MAX_SAMPLES;

            if (count < MAX_SAMPLES)
                count++;
        }

        public void BuildPath(Vector2 currentPosition, double nowMs, double shutterMs, Span<Vector4> outputPoints, out int pointCount, out float totalArcLength)
        {
            outputPoints[0] = new Vector4(currentPosition.X, currentPosition.Y, 0f, 0f);
            totalArcLength = 0f;

            if (count < 2 || shutterMs <= 0.1)
            {
                pointCount = 1;
                return;
            }

            Sample oldest = getSample(0);
            double effectiveShutter = Math.Min(shutterMs, Math.Max(0.0, nowMs - oldest.TimeMs));

            if (effectiveShutter < 0.05)
            {
                pointCount = 1;
                return;
            }

            float effectiveTauMax = (float)(effectiveShutter / shutterMs);
            bool addStationaryTail = effectiveTauMax < 0.999f;
            int curvePointCount = addStationaryTail ? MAX_PATH_POINTS - 1 : MAX_PATH_POINTS;

            for (int i = 1; i < curvePointCount; i++)
            {
                float frac = i / (float)(curvePointCount - 1);
                float warped = frac * (0.65f + 0.35f * frac);
                float tau = warped * effectiveTauMax;
                double targetTime = nowMs - tau * shutterMs;
                Vector2 pos = sampleAtTime(targetTime);
                outputPoints[i] = new Vector4(pos.X, pos.Y, tau, 0f);
            }

            if (addStationaryTail)
            {
                Vector2 tailPos = outputPoints[curvePointCount - 1].Xy;
                outputPoints[curvePointCount] = new Vector4(tailPos.X, tailPos.Y, 1f, 0f);
                pointCount = curvePointCount + 1;
            }
            else
            {
                pointCount = curvePointCount;
            }

            for (int i = 1; i < pointCount; i++)
                totalArcLength += Vector2.Distance(outputPoints[i - 1].Xy, outputPoints[i].Xy);
        }

        private Sample getSample(int logicalIndex)
        {
            int oldestIdx = (head - count + MAX_SAMPLES) % MAX_SAMPLES;
            return samples[(oldestIdx + logicalIndex) % MAX_SAMPLES];
        }

        private Vector2 sampleAtTime(double targetTime)
        {
            Sample first = getSample(0);
            if (targetTime <= first.TimeMs)
                return first.Position;

            Sample last = getSample(count - 1);
            if (targetTime >= last.TimeMs)
                return last.Position;

            // Binary search for the bracketing segment [idx, idx + 1].
            int lo = 0;
            int hi = count - 2;

            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                double tMid = getSample(mid).TimeMs;
                double tNext = getSample(mid + 1).TimeMs;

                if (targetTime < tMid)
                    hi = mid - 1;
                else if (targetTime > tNext)
                    lo = mid + 1;
                else
                {
                    lo = mid;
                    break;
                }
            }

            int idx = Math.Clamp(lo, 0, count - 2);
            Sample s1 = getSample(idx);
            Sample s2 = getSample(idx + 1);

            double span = s2.TimeMs - s1.TimeMs;
            float u = span > 1e-6 ? (float)Math.Clamp((targetTime - s1.TimeMs) / span, 0.0, 1.0) : 0f;

            if (count < 3)
                return Vector2.Lerp(s1.Position, s2.Position, u);

            Vector2 p1 = s1.Position;
            Vector2 p2 = s2.Position;
            Vector2 p0 = idx > 0 ? getSample(idx - 1).Position : p1 + (p1 - p2);
            Vector2 p3 = idx + 2 < count ? getSample(idx + 2).Position : p2 + (p2 - p1);

            return evaluateCentripetalCatmullRom(p0, p1, p2, p3, u);
        }

        private static Vector2 evaluateCentripetalCatmullRom(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float u)
        {
            float d01 = MathF.Max(MathF.Sqrt(Vector2.Distance(p0, p1)), 1e-4f);
            float d12 = MathF.Max(MathF.Sqrt(Vector2.Distance(p1, p2)), 1e-4f);
            float d23 = MathF.Max(MathF.Sqrt(Vector2.Distance(p2, p3)), 1e-4f);

            const float t0 = 0f;
            float t1 = t0 + d01;
            float t2 = t1 + d12;
            float t3 = t2 + d23;

            float t = t1 + u * d12;

            Vector2 a1 = ((t1 - t) / (t1 - t0)) * p0 + ((t - t0) / (t1 - t0)) * p1;
            Vector2 a2 = ((t2 - t) / (t2 - t1)) * p1 + ((t - t1) / (t2 - t1)) * p2;
            Vector2 a3 = ((t3 - t) / (t3 - t2)) * p2 + ((t - t2) / (t3 - t2)) * p3;

            Vector2 b1 = ((t2 - t) / (t2 - t0)) * a1 + ((t - t0) / (t2 - t0)) * a2;
            Vector2 b2 = ((t3 - t) / (t3 - t1)) * a2 + ((t - t1) / (t3 - t1)) * a3;

            return ((t2 - t) / (t2 - t1)) * b1 + ((t - t1) / (t2 - t1)) * b2;
        }

        private readonly record struct Sample(Vector2 Position, double TimeMs);
    }

    /// <summary>
    /// Wraps a cursor visual and applies zero-latency optical motion blur along its
    /// high-frequency trajectory, matching replay-renderer cursor smear.
    /// </summary>
    public partial class CursorMotionBlurContainer : Container
    {
        private const double base_shutter_ms = 22.0;
        private const float min_arc_length_for_blur = 0.75f;

        /// <summary>
        /// Whether this container belongs to the menu cursor (controlled by <see cref="OsuSetting.ToriiCursorMotionBlurInMenus"/>).
        /// </summary>
        public bool IsMenuCursor { get; init; }

        private readonly CursorMotionBlurTrajectory trajectory = new CursorMotionBlurTrajectory();
        private readonly Vector4[] pathPoints = new Vector4[CursorMotionBlurTrajectory.MAX_PATH_POINTS];
        private readonly BufferedDrawNodeSharedData sharedData = new BufferedDrawNodeSharedData(TexturePixelFormat.R8G8B8A8Float, pixelSnapping: false, clipToRootNode: false);

        private IBindable<bool> blurEnabled = null!;
        private IBindable<float> blurStrength = null!;
        private IBindable<bool> blurInMenus = null!;
        private IShader? motionBlurShader;

        private int activePointCount;
        private bool hasActiveBlur;
        private bool wasActiveLastFrame;
        private bool wasBlurringLastFrame;

        public CursorMotionBlurContainer()
        {
            // Preserve straight-to-premultiplied alpha compositing when capturing the cursor into an offscreen buffer.
            Blending = new BlendingParameters
            {
                Source = BlendingType.SrcAlpha,
                Destination = BlendingType.OneMinusSrcAlpha,
                SourceAlpha = BlendingType.One,
                DestinationAlpha = BlendingType.OneMinusSrcAlpha,
                RGBEquation = BlendingEquation.Add,
                AlphaEquation = BlendingEquation.Add,
            };
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config, ShaderManager shaders)
        {
            blurEnabled = config.GetBindable<bool>(OsuSetting.ToriiCursorMotionBlur);
            blurStrength = config.GetBindable<float>(OsuSetting.ToriiCursorMotionBlurStrength);
            blurInMenus = config.GetBindable<bool>(OsuSetting.ToriiCursorMotionBlurInMenus);

            motionBlurShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, @"CursorMotionBlur");
        }

        private bool isEffectEnabled => blurEnabled.Value && (!IsMenuCursor || blurInMenus.Value);

        private static double getNowMs() => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

        /// <summary>
        /// Records a high-frequency cursor position sample in screen space.
        /// </summary>
        public void RecordSample(Vector2 screenSpacePosition)
        {
            if (!isEffectEnabled || !IsPresent)
                return;

            double shutterMs = base_shutter_ms * blurStrength.Value;
            double maxGapMs = Math.Max(shutterMs * 2.5, 120.0);
            trajectory.Record(screenSpacePosition, getNowMs(), maxGapMs);
        }

        /// <summary>
        /// Clears the motion history (for example, when the cursor is re-shown after a pause or screen transition).
        /// </summary>
        public void ResetMotionHistory()
        {
            trajectory.Clear();
            hasActiveBlur = false;
            activePointCount = 0;

            if (wasBlurringLastFrame)
            {
                wasBlurringLastFrame = false;
                Invalidate(Invalidation.DrawNode);
            }
        }

        protected override void Update()
        {
            base.Update();

            bool active = isEffectEnabled && IsPresent;

            if (!active)
            {
                if (wasActiveLastFrame || wasBlurringLastFrame)
                {
                    wasActiveLastFrame = false;
                    wasBlurringLastFrame = false;
                    hasActiveBlur = false;
                    activePointCount = 0;
                    trajectory.Clear();
                    Invalidate(Invalidation.DrawNode);
                }

                return;
            }

            wasActiveLastFrame = true;

            double nowMs = getNowMs();
            double shutterMs = base_shutter_ms * blurStrength.Value;
            double maxGapMs = Math.Max(shutterMs * 2.5, 120.0);
            Vector2 currentCenter = ToScreenSpace(OriginPosition);

            trajectory.Record(currentCenter, nowMs, maxGapMs);
            trajectory.BuildPath(currentCenter, nowMs, shutterMs, pathPoints, out activePointCount, out float totalArcLength);

            hasActiveBlur = activePointCount >= 2 && totalArcLength >= min_arc_length_for_blur;

            if (hasActiveBlur || wasBlurringLastFrame)
            {
                wasBlurringLastFrame = hasActiveBlur;
                Invalidate(Invalidation.DrawNode);
            }
        }

        protected override DrawNode CreateDrawNode() => new CursorMotionBlurDrawNode(this, sharedData);

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);
            sharedData.Dispose();
        }

        private sealed class CursorMotionBlurDrawNode : CompositeDrawableDrawNode
        {
            protected new CursorMotionBlurContainer Source => (CursorMotionBlurContainer)base.Source;

            private readonly BufferedDrawNodeSharedData sharedData;
            private readonly Vector4[] points = new Vector4[CursorMotionBlurTrajectory.MAX_PATH_POINTS];

            private IShader? motionBlurShader;
            private bool blurActive;
            private int pointCount;
            private RectangleF captureRect;
            private RectangleF blurRect;
            private Vector2 halfCaptureSize;
            private IUniformBuffer<CursorMotionBlurParameters>? parametersBuffer;

            public CursorMotionBlurDrawNode(CursorMotionBlurContainer source, BufferedDrawNodeSharedData sharedData)
                : base(source)
            {
                this.sharedData = sharedData;
            }

            public override void ApplyState()
            {
                base.ApplyState();

                motionBlurShader = Source.motionBlurShader;
                blurActive = Source.hasActiveBlur && motionBlurShader != null;
                pointCount = Math.Clamp(Source.activePointCount, 0, CursorMotionBlurTrajectory.MAX_PATH_POINTS);

                if (!blurActive || pointCount < 2)
                {
                    blurActive = false;
                    return;
                }

                for (int i = 0; i < pointCount; i++)
                    points[i] = Source.pathPoints[i];

                Vector2 currentCenter = points[0].Xy;
                float maxDx = 0f;
                float maxDy = 0f;

                accumulateBounds(Source, currentCenter, ref maxDx, ref maxDy, 0);

                float halfW = Math.Clamp(MathF.Ceiling(maxDx * 2.2f + 24f), 48f, 384f);
                float halfH = Math.Clamp(MathF.Ceiling(maxDy * 2.2f + 24f), 48f, 384f);

                halfCaptureSize = new Vector2(halfW, halfH);
                captureRect = new RectangleF(currentCenter.X - halfW, currentCenter.Y - halfH, halfW * 2f, halfH * 2f);

                float minX = currentCenter.X;
                float maxX = currentCenter.X;
                float minY = currentCenter.Y;
                float maxY = currentCenter.Y;

                for (int i = 1; i < pointCount; i++)
                {
                    Vector2 p = points[i].Xy;
                    if (p.X < minX) minX = p.X;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.Y > maxY) maxY = p.Y;
                }

                blurRect = new RectangleF(
                    minX - halfW - 2f,
                    minY - halfH - 2f,
                    (maxX - minX) + halfW * 2f + 4f,
                    (maxY - minY) + halfH * 2f + 4f);
            }

            private static void accumulateBounds(Drawable drawable, Vector2 center, ref float maxDx, ref float maxDy, int depth)
            {
                if (depth > 8 || !drawable.IsPresent)
                    return;

                if (drawable is Container container)
                {
                    RectangleF aabb = drawable.ScreenSpaceDrawQuad.AABBFloat;
                    if (container.EdgeEffect.Type != EdgeEffectType.None)
                        aabb = aabb.Inflate(container.EdgeEffect.Radius * 1.5f);

                    if (aabb.Width > 0 && aabb.Height > 0)
                        updateHalfExtents(aabb, center, ref maxDx, ref maxDy);

                    var children = container.Children;
                    for (int i = 0; i < children.Count; i++)
                        accumulateBounds(children[i], center, ref maxDx, ref maxDy, depth + 1);
                }
                else
                {
                    RectangleF aabb = drawable.ScreenSpaceDrawQuad.AABBFloat;
                    if (aabb.Width > 0 && aabb.Height > 0)
                        updateHalfExtents(aabb, center, ref maxDx, ref maxDy);
                }
            }

            private static void updateHalfExtents(RectangleF aabb, Vector2 center, ref float maxDx, ref float maxDy)
            {
                float dx = MathF.Max(MathF.Abs(aabb.Left - center.X), MathF.Abs(aabb.Right - center.X));
                float dy = MathF.Max(MathF.Abs(aabb.Top - center.Y), MathF.Abs(aabb.Bottom - center.Y));

                if (dx > maxDx) maxDx = dx;
                if (dy > maxDy) maxDy = dy;
            }

            protected override bool CanDrawOpaqueInterior => !blurActive;

            protected override void Draw(IRenderer renderer)
            {
                if (!blurActive || motionBlurShader == null || captureRect.Width <= 0 || captureRect.Height <= 0)
                {
                    base.Draw(renderer);
                    return;
                }

                if (!sharedData.IsInitialised)
                    sharedData.Initialise(renderer);

                IFrameBuffer cursorBuffer = sharedData.MainBuffer;
                int bufW = Math.Clamp((int)MathF.Ceiling(captureRect.Width), 1, 1024);
                int bufH = Math.Clamp((int)MathF.Ceiling(captureRect.Height), 1, 1024);
                cursorBuffer.Size = new Vector2(bufW, bufH);

                RectangleI screenSpaceMaskingRect = new RectangleI((int)MathF.Floor(captureRect.X), (int)MathF.Floor(captureRect.Y), bufW + 1, bufH + 1);
                renderer.PushMaskingInfo(new MaskingInfo
                {
                    ScreenSpaceAABB = screenSpaceMaskingRect,
                    MaskingRect = captureRect,
                    ToMaskingSpace = Matrix3.Identity,
                    BlendRange = 1,
                    AlphaExponent = 1,
                }, true);
                renderer.PushViewport(new RectangleI(0, 0, bufW, bufH));
                renderer.PushScissor(new RectangleI(0, 0, bufW, bufH));
                renderer.PushScissorOffset(screenSpaceMaskingRect.Location);

                cursorBuffer.Bind();

                try
                {
                    renderer.PushOrtho(captureRect);
                    renderer.Clear(new ClearInfo(new Color4(0, 0, 0, 0)));
                    base.Draw(renderer);
                    renderer.PopOrtho();
                }
                finally
                {
                    cursorBuffer.Unbind();
                    renderer.PopScissorOffset();
                    renderer.PopScissor();
                    renderer.PopViewport();
                    renderer.PopMaskingInfo();
                }

                RectangleI vp = renderer.Viewport;
                RectangleF viewportRect = new RectangleF(vp.X, vp.Y, vp.Width, vp.Height);
                RectangleF clippedBlurRect = RectangleF.Intersect(blurRect, viewportRect);

                if (clippedBlurRect.Width <= 0 || clippedBlurRect.Height <= 0)
                    return;

                parametersBuffer ??= renderer.CreateUniformBuffer<CursorMotionBlurParameters>();
                parametersBuffer.Data = new CursorMotionBlurParameters
                {
                    BlurRect = new Vector4(clippedBlurRect.X, clippedBlurRect.Y, clippedBlurRect.Width, clippedBlurRect.Height),
                    CursorParams = new Vector4(halfCaptureSize.X, halfCaptureSize.Y, pointCount, 48f),
                    KernelParams = new Vector4(0.16f, 0.08f, 0.55f, 0.75f),
                    StyleParams = new Vector4(0.45f, 0f, 0f, 0f),
                    P0 = points[0],
                    P1 = points[1],
                    P2 = points[2],
                    P3 = points[3],
                    P4 = points[4],
                    P5 = points[5],
                    P6 = points[6],
                    P7 = points[7],
                    P8 = points[8],
                    P9 = points[9],
                    P10 = points[10],
                    P11 = points[11],
                    P12 = points[12],
                    P13 = points[13],
                    P14 = points[14],
                    P15 = points[15],
                    P16 = points[16],
                    P17 = points[17],
                    P18 = points[18],
                    P19 = points[19],
                    P20 = points[20],
                    P21 = points[21],
                    P22 = points[22],
                    P23 = points[23],
                    P24 = points[24],
                    P25 = points[25],
                    P26 = points[26],
                    P27 = points[27],
                    P28 = points[28],
                    P29 = points[29],
                    P30 = points[30],
                    P31 = points[31],
                };

                renderer.SetBlend(new BlendingParameters
                {
                    Source = BlendingType.One,
                    Destination = BlendingType.OneMinusSrcAlpha,
                    SourceAlpha = BlendingType.One,
                    DestinationAlpha = BlendingType.OneMinusSrcAlpha,
                    RGBEquation = BlendingEquation.Add,
                    AlphaEquation = BlendingEquation.Add,
                });

                motionBlurShader.Bind();
                motionBlurShader.BindUniformBlock(@"m_CursorMotionBlurParameters", parametersBuffer);
                renderer.DrawQuad(cursorBuffer.Texture, clippedBlurRect, ColourInfo.SingleColour(Color4.White));
                motionBlurShader.Unbind();
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                parametersBuffer?.Dispose();
            }

            [StructLayout(LayoutKind.Sequential, Pack = 1)]
            private record struct CursorMotionBlurParameters
            {
                public UniformVector4 BlurRect;
                public UniformVector4 CursorParams;
                public UniformVector4 KernelParams;
                public UniformVector4 StyleParams;
                public UniformVector4 P0;
                public UniformVector4 P1;
                public UniformVector4 P2;
                public UniformVector4 P3;
                public UniformVector4 P4;
                public UniformVector4 P5;
                public UniformVector4 P6;
                public UniformVector4 P7;
                public UniformVector4 P8;
                public UniformVector4 P9;
                public UniformVector4 P10;
                public UniformVector4 P11;
                public UniformVector4 P12;
                public UniformVector4 P13;
                public UniformVector4 P14;
                public UniformVector4 P15;
                public UniformVector4 P16;
                public UniformVector4 P17;
                public UniformVector4 P18;
                public UniformVector4 P19;
                public UniformVector4 P20;
                public UniformVector4 P21;
                public UniformVector4 P22;
                public UniformVector4 P23;
                public UniformVector4 P24;
                public UniformVector4 P25;
                public UniformVector4 P26;
                public UniformVector4 P27;
                public UniformVector4 P28;
                public UniformVector4 P29;
                public UniformVector4 P30;
                public UniformVector4 P31;
            }
        }
    }
}
