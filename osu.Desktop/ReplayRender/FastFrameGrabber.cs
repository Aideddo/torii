#nullable enable

using System;
using System.Buffers;
using System.Collections;
using System.Linq;
using System.Reflection;
using osu.Framework.Graphics.Rendering;
using Veldrid;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// High-throughput, quad-buffered ring GPU staging readback for Veldrid framebuffers.
    /// Avoids per-frame D3D11/Vulkan texture+fence allocations, pipeline stalls, and ImageSharp allocations.
    /// </summary>
    internal sealed class FastFrameGrabber : IDisposable
    {
        private const int buffer_slots = 6;

        private readonly IRenderer renderer;
        private readonly GraphicsDevice? device;
        private readonly ResourceFactory? factory;
        private readonly PropertyInfo? nativeTextureProp;
        private readonly PropertyInfo? textureResourcesField;
        private readonly MethodInfo? getResourceListMethod;
        private readonly PropertyInfo? resourceTextureProp;
        private readonly FieldInfo? resourceTextureField;

        private readonly Texture?[] stagingTextures = new Texture?[buffer_slots];
        private readonly CommandList?[] commandLists = new CommandList?[buffer_slots];
        private readonly Fence?[] fences = new Fence?[buffer_slots];
        private readonly bool[] slotPending = new bool[buffer_slots];

        private uint allocatedWidth;
        private uint allocatedHeight;
        private PixelFormat allocatedFormat;
        private int currentSlot;

        public bool IsAvailable => device != null && factory != null;

        public FastFrameGrabber(IRenderer renderer)
        {
            this.renderer = renderer;

            try
            {
                nativeTextureProp = typeof(osu.Framework.Graphics.Textures.Texture).GetProperty("NativeTexture", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

                Type rType = renderer.GetType();
                PropertyInfo? devProp = rType.GetProperty("Device", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                PropertyInfo? facProp = rType.GetProperty("Factory", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                device = devProp?.GetValue(renderer) as GraphicsDevice;
                factory = facProp?.GetValue(renderer) as ResourceFactory;

                if (device != null && factory != null)
                {
                    Type? veldridTexType = rType.Assembly.GetType("osu.Framework.Graphics.Veldrid.Textures.VeldridTexture");
                    if (veldridTexType != null)
                    {
                        getResourceListMethod = veldridTexType.GetMethod("GetResourceList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        textureResourcesField = veldridTexType.GetProperty("TextureResources", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                }

                // Resolve VeldridTextureResources.Texture property/field lazily on first use too.
                if (getResourceListMethod != null)
                {
                    Type? elemType = getResourceListMethod.ReturnType.GetElementType()
                        ?? getResourceListMethod.ReturnType.GetGenericArguments().FirstOrDefault();
                    if (elemType != null)
                    {
                        resourceTextureProp = elemType.GetProperty("Texture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        resourceTextureField = elemType.GetField("Texture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                }
            }
            catch
            {
                device = null;
                factory = null;
            }
        }

        public bool TryCaptureFrame(IFrameBuffer frameBuffer, Action<byte[], int> onFrameReady)
        {
            if (device == null || factory == null)
                return false;

            Texture? srcTex = resolveVeldridTexture(frameBuffer);
            if (srcTex == null)
                return false;

            ensureStagingResources(srcTex, onFrameReady);

            int slot = currentSlot;

            // 1. Read back the oldest frame in the ring (GPU copy already overlapped with 3+ rendered frames)
            if (slotPending[slot])
            {
                readSlot(slot, onFrameReady);
                slotPending[slot] = false;
            }

            // 2. Submit async GPU copy for the CURRENT frame immediately into this freed slot
            CommandList cmd = commandLists[slot]!;
            Fence fence = fences[slot]!;
            Texture staging = stagingTextures[slot]!;

            fence.Reset();
            cmd.Begin();
            cmd.CopyTexture(srcTex, staging);
            cmd.End();
            device.SubmitCommands(cmd, fence);
            slotPending[slot] = true;

            currentSlot = (slot + 1) % buffer_slots;
            return true;
        }

        public void FlushPending(Action<byte[], int> onFrameReady)
        {
            if (device == null)
                return;

            for (int i = 0; i < buffer_slots; i++)
            {
                int slot = (currentSlot + i) % buffer_slots;
                if (slotPending[slot])
                {
                    readSlot(slot, onFrameReady);
                    slotPending[slot] = false;
                }
            }
        }

        private unsafe void readSlot(int slot, Action<byte[], int> onFrameReady)
        {
            if (device == null)
                return;

            Fence fence = fences[slot]!;
            Texture staging = stagingTextures[slot]!;

            device.WaitForFence(fence);

            MappedResource mapped = device.Map(staging, MapMode.Read);
            try
            {
                int w = (int)allocatedWidth;
                int h = (int)allocatedHeight;
                int tightRowBytes = w * 4;
                int totalBytes = tightRowBytes * h;
                int srcRowPitch = (int)mapped.RowPitch;
                byte* srcBase = (byte*)mapped.Data.ToPointer();

                byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
                bool flipVertical = !device.IsUvOriginTopLeft;

                fixed (byte* dstBase = buffer)
                {
                    if (srcRowPitch == tightRowBytes && !flipVertical)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                        {
                            int srcY = flipVertical ? (h - 1 - y) : y;
                            Buffer.MemoryCopy(srcBase + srcY * srcRowPitch, dstBase + y * tightRowBytes, tightRowBytes, tightRowBytes);
                        }
                    }
                }

                onFrameReady(buffer, totalBytes);
            }
            finally
            {
                device.Unmap(staging);
            }
        }

        private Texture? resolveVeldridTexture(IFrameBuffer frameBuffer)
        {
            osu.Framework.Graphics.Textures.Texture? fwTex = frameBuffer.Texture;
            if (fwTex == null || nativeTextureProp == null)
                return null;

            object? nativeTex = nativeTextureProp.GetValue(fwTex);
            if (nativeTex == null)
                return null;

            object? listObj = getResourceListMethod?.Invoke(nativeTex, null);
            if (listObj is not IEnumerable list)
                return null;

            foreach (object? res in list)
            {
                if (res == null)
                    continue;

                if (resourceTextureProp != null)
                    return resourceTextureProp.GetValue(res) as Texture;

                if (resourceTextureField != null)
                    return resourceTextureField.GetValue(res) as Texture;

                // Lazy fallback resolution
                Type t = res.GetType();
                PropertyInfo? p = t.GetProperty("Texture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null)
                    return p.GetValue(res) as Texture;
                FieldInfo? f = t.GetField("Texture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null)
                    return f.GetValue(res) as Texture;
            }

            return null;
        }

        private void ensureStagingResources(Texture srcTex, Action<byte[], int> onFrameReady)
        {
            uint width = srcTex.Width;
            uint height = srcTex.Height;
            PixelFormat format = srcTex.Format;

            if (stagingTextures[0] != null && allocatedWidth == width && allocatedHeight == height && allocatedFormat == format)
                return;

            // Drain any in-flight GPU readback using the previous staging textures before recreating them.
            FlushPending(onFrameReady);
            disposeStagingResources();

            for (int i = 0; i < buffer_slots; i++)
            {
                stagingTextures[i] = factory!.CreateTexture(new TextureDescription(
                    width,
                    height,
                    srcTex.Depth,
                    srcTex.MipLevels,
                    srcTex.ArrayLayers,
                    format,
                    TextureUsage.Staging,
                    srcTex.Type,
                    srcTex.SampleCount));
                commandLists[i] = factory.CreateCommandList();
                fences[i] = factory.CreateFence(signaled: true);
                slotPending[i] = false;
            }

            allocatedWidth = width;
            allocatedHeight = height;
            allocatedFormat = format;
        }

        private void disposeStagingResources()
        {
            for (int i = 0; i < buffer_slots; i++)
            {
                try { fences[i]?.Dispose(); } catch { }
                try { commandLists[i]?.Dispose(); } catch { }
                try { stagingTextures[i]?.Dispose(); } catch { }
                fences[i] = null;
                commandLists[i] = null;
                stagingTextures[i] = null;
                slotPending[i] = false;
            }
        }

        public void Dispose() => disposeStagingResources();
    }
}
