// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Sprites;
using osu.Game.Screens.Select;

namespace osu.Game.Graphics.Backdrops
{
    /// <summary>
    /// Torii DARK GLASS: <see cref="IBackdropProvider"/> respaldado por el <see cref="BufferedContainer"/>
    /// que envuelve la escena (fondo + pantallas). El capture-buffer dibuja la escena NITIDA en pantalla
    /// (DrawOriginal=true, sin blur) y ademas guarda su textura, de la que sacamos vistas sincronizadas.
    /// El blur lo aplica cada panel sobre su propia vista (ver GlassBackdrop), asi solo se blurea la
    /// region visible del panel abierto en vez de toda la pantalla.
    /// </summary>
    public class SceneBufferBackdropProvider : IBackdropProvider
    {
        private readonly BufferedContainer sceneBuffer;
        private readonly BufferedContainer? blurredSceneBuffer;

        private readonly List<WeakReference<BufferedContainerView<Drawable>>> sceneViews = new List<WeakReference<BufferedContainerView<Drawable>>>();
        private readonly List<WeakReference<BufferedContainerView<Drawable>>> blurredViews = new List<WeakReference<BufferedContainerView<Drawable>>>();

        private WeakReference<IPanelBackdrop>? activePanelBackdropRef;

        public SceneBufferBackdropProvider(BufferedContainer sceneBuffer, BufferedContainer? blurredSceneBuffer = null)
        {
            this.sceneBuffer = sceneBuffer;
            this.blurredSceneBuffer = blurredSceneBuffer;
        }

        public bool Available => true;

        public IPanelBackdrop? ActivePanelBackdrop =>
            activePanelBackdropRef != null && activePanelBackdropRef.TryGetTarget(out var target) ? target : null;

        public event Action<IPanelBackdrop?>? ActivePanelBackdropChanged;

        public void RegisterActivePanelBackdrop(IPanelBackdrop panelBackdrop)
        {
            if (ReferenceEquals(ActivePanelBackdrop, panelBackdrop))
                return;

            activePanelBackdropRef = new WeakReference<IPanelBackdrop>(panelBackdrop);
            ActivePanelBackdropChanged?.Invoke(panelBackdrop);
        }

        public void UnregisterActivePanelBackdrop(IPanelBackdrop panelBackdrop)
        {
            // Identity-checked so a stale OnExiting from an older SongSelect never clears a newer one.
            if (!ReferenceEquals(ActivePanelBackdrop, panelBackdrop))
                return;

            activePanelBackdropRef = null;
            ActivePanelBackdropChanged?.Invoke(null);
        }

        public BufferedContainerView<Drawable> CreateSceneView()
        {
            var view = sceneBuffer.CreateView();
            view.SynchronisedDrawQuad = true;
            sceneViews.Add(new WeakReference<BufferedContainerView<Drawable>>(view));
            return view;
        }

        public BufferedContainerView<Drawable>? CreateBlurredSceneView()
        {
            if (blurredSceneBuffer == null)
                return null;

            var view = blurredSceneBuffer.CreateView();
            view.SynchronisedDrawQuad = true;
            view.DisplayOriginalEffects = true;
            blurredViews.Add(new WeakReference<BufferedContainerView<Drawable>>(view));
            return view;
        }

        /// <summary>
        /// Returns true if at least one live consumer of <see cref="CreateSceneView"/> is currently visible on screen.
        /// </summary>
        public bool HasVisibleSceneConsumer(RectangleF viewportBounds) => hasVisibleConsumer(sceneViews, viewportBounds);

        /// <summary>
        /// Returns true if at least one live consumer of <see cref="CreateBlurredSceneView"/> is currently visible on screen.
        /// </summary>
        public bool HasVisibleBlurredConsumer(RectangleF viewportBounds) => hasVisibleConsumer(blurredViews, viewportBounds);

        private static bool hasVisibleConsumer(List<WeakReference<BufferedContainerView<Drawable>>> list, RectangleF viewportBounds)
        {
            bool anyVisible = false;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (!list[i].TryGetTarget(out var view))
                {
                    list.RemoveAt(i);
                    continue;
                }

                if (!anyVisible && isVisibleOnScreen(view, viewportBounds))
                    anyVisible = true;
            }

            return anyVisible;
        }

        private static bool isVisibleOnScreen(Drawable drawable, RectangleF viewportBounds)
        {
            if (!drawable.IsLoaded || !drawable.IsPresent || drawable.Parent == null || drawable.Alpha <= 0f)
                return false;

            float effectiveAlpha = drawable.Alpha;

            for (CompositeDrawable? p = drawable.Parent; p != null; p = p.Parent)
            {
                if (!p.IsPresent)
                    return false;

                effectiveAlpha *= p.Alpha;
                if (effectiveAlpha <= 0.001f)
                    return false;

                if (p.Masking)
                {
                    RectangleF inter = RectangleF.Intersect(p.ScreenSpaceDrawQuad.AABBFloat, viewportBounds);
                    if (inter.Width <= 0 || inter.Height <= 0)
                        return false;
                }
            }

            return true;
        }
    }
}
