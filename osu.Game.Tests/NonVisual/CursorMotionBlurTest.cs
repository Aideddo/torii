// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using osu.Framework.Graphics.Shaders;
using osu.Framework.IO.Stores;
using osu.Game.Graphics.Cursor;
using osuTK;
using Veldrid.SPIRV;

namespace osu.Game.Tests.NonVisual
{
    [TestFixture]
    public partial class CursorMotionBlurTest
    {
        private static readonly Regex include_regex = new Regex(@"^\s*#\s*include\s+[""<](.*)["">]", RegexOptions.Compiled);
        private static readonly Regex uniform_set_regex = new Regex(@"^(\s*layout\s*\(.*)set\s*=\s*(-?\d)(.*\)\s*(?:(?:readonly\s*)?buffer|uniform))", RegexOptions.Multiline | RegexOptions.Compiled);

        [Test]
        public void TestStationaryCursorBypassesBlur()
        {
            var trajectory = new CursorMotionBlurTrajectory();
            Vector2 pos = new Vector2(500, 300);

            trajectory.Record(pos, 100.0, 120.0);
            trajectory.Record(pos, 105.0, 120.0);
            trajectory.Record(pos, 110.0, 120.0);

            Span<Vector4> points = stackalloc Vector4[CursorMotionBlurTrajectory.MAX_PATH_POINTS];
            trajectory.BuildPath(pos, 112.0, 16.0, points, out int pointCount, out float arcLength);

            Assert.That(pointCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(points[0].Xy, Is.EqualTo(pos));
            Assert.That(points[0].Z, Is.EqualTo(0f));
            Assert.That(arcLength, Is.LessThan(0.75f));
        }

        [Test]
        public void TestMovingCursorAnchorsLiveTipWithZeroDelay()
        {
            var trajectory = new CursorMotionBlurTrajectory();

            trajectory.Record(new Vector2(100, 100), 0.0, 120.0);
            trajectory.Record(new Vector2(200, 140), 5.0, 120.0);
            trajectory.Record(new Vector2(320, 220), 10.0, 120.0);
            trajectory.Record(new Vector2(460, 260), 15.0, 120.0);

            Vector2 liveTip = new Vector2(520, 280);
            trajectory.Record(liveTip, 17.0, 120.0);

            Span<Vector4> points = stackalloc Vector4[CursorMotionBlurTrajectory.MAX_PATH_POINTS];
            trajectory.BuildPath(liveTip, 17.0, 16.0, points, out int pointCount, out float arcLength);

            Assert.That(pointCount, Is.EqualTo(CursorMotionBlurTrajectory.MAX_PATH_POINTS));
            Assert.That(points[0].Xy, Is.EqualTo(liveTip));
            Assert.That(points[0].Z, Is.EqualTo(0f));
            Assert.That(arcLength, Is.GreaterThan(300f));

            for (int i = 1; i < pointCount; i++)
                Assert.That(points[i].Z, Is.GreaterThanOrEqualTo(points[i - 1].Z));

            Assert.That(points[pointCount - 1].Z, Is.EqualTo(1f).Within(1e-4f));
        }

        [Test]
        public void TestLargeTimeGapResetsHistory()
        {
            var trajectory = new CursorMotionBlurTrajectory();

            trajectory.Record(new Vector2(100, 100), 10.0, 120.0);
            trajectory.Record(new Vector2(200, 200), 15.0, 120.0);

            // Simulate unpausing or returning to gameplay 500ms later at a different position.
            Vector2 newPos = new Vector2(900, 700);
            trajectory.Record(newPos, 515.0, 120.0);

            Assert.That(trajectory.Count, Is.EqualTo(1));

            Span<Vector4> points = stackalloc Vector4[CursorMotionBlurTrajectory.MAX_PATH_POINTS];
            trajectory.BuildPath(newPos, 515.0, 16.0, points, out int pointCount, out float arcLength);

            Assert.That(pointCount, Is.EqualTo(1));
            Assert.That(arcLength, Is.EqualTo(0f));
        }

        [Test]
        public void TestHighStrengthHighPollingRatePreservesFullShutterWindow()
        {
            var trajectory = new CursorMotionBlurTrajectory();

            // 4000 Hz (0.25ms spacing) over 100ms = 401 samples.
            for (int i = 0; i <= 400; i++)
            {
                double t = i * 0.25;
                trajectory.Record(new Vector2(100f + i * 2f, 200f + MathF.Sin(i * 0.05f) * 80f), t, 220.0);
            }

            Vector2 liveTip = new Vector2(900f, 200f + MathF.Sin(400 * 0.05f) * 80f);
            Span<Vector4> points = stackalloc Vector4[CursorMotionBlurTrajectory.MAX_PATH_POINTS];
            trajectory.BuildPath(liveTip, 100.0, 88.0, points, out int pointCount, out float arcLength);

            Assert.That(pointCount, Is.EqualTo(CursorMotionBlurTrajectory.MAX_PATH_POINTS));
            Assert.That(points[0].Xy, Is.EqualTo(liveTip));
            Assert.That(points[0].Z, Is.EqualTo(0f));
            Assert.That(points[CursorMotionBlurTrajectory.MAX_PATH_POINTS - 1].Z, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(arcLength, Is.GreaterThan(700f));
        }

        [Test]
        public void TestCursorMotionBlurShaderCompilesToSpirvAndCrossTargets()
        {
            var store = new ResourceStore<byte[]>();
            store.AddStore(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(osu.Framework.Game).Assembly), @"Resources/Shaders"));
            store.AddStore(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(OsuGameBase).Assembly), @"Resources/Shaders"));

            byte[]? fragBytes = store.Get(@"sh_CursorMotionBlur.fs");
            Assert.That(fragBytes, Is.Not.Null, "sh_CursorMotionBlur.fs must be embedded in osu.Game");

            byte[]? vertBytes = store.Get(@"sh_Texture2D.vs");
            Assert.That(vertBytes, Is.Not.Null);

            string vertText = preprocessShader(store, vertBytes!, isVertex: true);
            string fragText = preprocessShader(store, fragBytes!, isVertex: false);

            var compilationStore = new ShaderCompilationStore();

            var hlsl = compilationStore.CompileVertexFragment(vertText, fragText, CrossCompileTarget.HLSL);
            Assert.That(hlsl.VertexBytes.Length, Is.GreaterThan(0));
            Assert.That(hlsl.FragmentBytes.Length, Is.GreaterThan(0));
            Assert.That(hlsl.FragmentText, Does.Contain("m_CursorMotionBlurParameters"));

            var glsl = compilationStore.CompileVertexFragment(vertText, fragText, CrossCompileTarget.GLSL);
            Assert.That(glsl.FragmentText, Is.Not.Empty);
        }

        private static string preprocessShader(IResourceStore<byte[]> store, byte[] mainBytes, bool isVertex)
        {
            var header = new StringBuilder();
            var body = new StringBuilder();
            body.AppendLine("#define OSU_GRAPHICS_NO_SSBO");

            void appendWithIncludes(byte[] bytes, bool isMain)
            {
                if (isMain)
                {
                    appendWithIncludes(store.Get(@"Internal/sh_Compatibility.h")!, false);
                    appendWithIncludes(store.Get(@"Internal/sh_GlobalUniforms.h")!, false);
                }

                using var reader = new StreamReader(new MemoryStream(bytes));
                while (reader.ReadLine() is string line)
                {
                    if (line.StartsWith("#version", StringComparison.Ordinal))
                    {
                        header.Insert(0, line + '\n');
                        continue;
                    }

                    if (line.StartsWith("#extension", StringComparison.Ordinal))
                    {
                        header.AppendLine(line);
                        continue;
                    }

                    var match = include_regex.Match(line);
                    if (match.Success)
                    {
                        string includeName = match.Groups[1].Value.Trim();
                        byte[]? inc = store.Get(includeName) ?? store.Get($"Internal/{includeName}");
                        Assert.That(inc, Is.Not.Null, $"Missing shader include: {includeName}");
                        appendWithIncludes(inc!, false);
                    }
                    else
                    {
                        body.AppendLine(line);
                    }
                }
            }

            appendWithIncludes(mainBytes, true);

            string code = body.ToString();
            string outputCode = Encoding.UTF8.GetString(store.Get(isVertex ? @"Internal/sh_Vertex_Output.h" : @"Internal/sh_Fragment_Output.h")!);
            const string realMain = "__internal_real_main";
            outputCode = outputCode.Replace("{{ real_main }}", realMain, StringComparison.Ordinal)
                                   .Replace("{{ fragment_output_layout }}", string.Empty, StringComparison.Ordinal)
                                   .Replace("{{ fragment_output_assignment }}", string.Empty, StringComparison.Ordinal);
            code = Regex.Replace(code, @"void main\((.*)\)", $"void {realMain}()") + '\n' + outputCode + '\n';

            code = header.ToString() + code;

            int minSet = 0;

            foreach (Match m in uniform_set_regex.Matches(code))
            {
                if (int.TryParse(m.Groups[2].Value, out int setVal) && setVal < minSet)
                    minSet = setVal;
            }

            if (minSet < 0)
            {
                code = uniform_set_regex.Replace(code, match =>
                {
                    int shifted = int.Parse(match.Groups[2].Value) + Math.Abs(minSet);
                    return $"{match.Groups[1].Value}set = {shifted}{match.Groups[3].Value}";
                });
            }

            return code;
        }
    }
}
