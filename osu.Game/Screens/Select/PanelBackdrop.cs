// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Utils;
using osu.Game.Screens.Backgrounds;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Drawables;
using osu.Game.Performance;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Select
{
    /// <summary>
    /// torii DARK GLASS: fuente compartida para el vidrio (frost) de los paneles del carousel.
    /// UNA sola imagen fullscreen del beatmap actual, blureada, dibujada INVISIBLE (AlwaysPresent + Alpha 0:
    /// renderiza su framebuffer pero no se ve en pantalla, asi el wallpaper real queda intacto). Cada panel
    /// saca un <see cref="BufferedContainerView{T}"/> con SynchronisedDrawQuad que muestra la porcion del blur
    /// alineada a su posicion en pantalla. Un solo blur compartido, continuo al scrollear, sin feedback.
    /// El buffer va CACHEADO y lo redibujamos a mano (ver <see cref="Update"/>). Su contenido solo cambia
    /// cuando cambia el mapa, pero sin cache se rehacia entero 60 veces por segundo: era el item mas caro de
    /// song select, un blur fullscreen completo por cuadro para una imagen que estaba quieta.
    ///
    /// El intento anterior de cachearlo fallo y quedo documentado aca ("el buffer arrancaba vacio en algunos
    /// mapas"). El motivo: un BufferedContainer cacheado NO se entera de nada que pase adentro suyo. El sprite
    /// entra por LoadComponentAsync, eso invalida con source Child, y el LayoutValue del buffer solo escucha
    /// Self y Parent. Nunca se redibuja y el buffer queda con lo que hubiera (nada) para siempre.
    ///
    /// Por eso el cache va acompaniado de ForceRedraw explicito mientras el contenido cambia.
    /// </summary>
    public partial class PanelBackdrop : CompositeDrawable, IPanelBackdrop
    {
        private readonly BufferedContainer buffered;
        private readonly Container spriteContainer;

        /// <summary>
        /// Hasta cuando hay que seguir redibujando el buffer. Cubre el crossfade de 300ms entre
        /// mapas: mientras el sprite hace su fade el contenido cambia en cada cuadro.
        /// </summary>
        private double redrawUntil;

        private Vector2 lastDrawSize;

        [Resolved]
        private IBindable<WorkingBeatmap> working { get; set; } = null!;

        [Resolved(CanBeNull = true)]
        private BackgroundScreenStack? backgroundStack { get; set; }

        /// <summary>
        /// Ultimo tamanio al que alineamos el buffer cacheado. El desplazamiento de parallax
        /// mueve <see cref="buffered"/> en si (Position) sin cambiar su tamanio, logrando parallax
        /// 1:1 en todos los paneles y wedges con CERO redibujos de FBO.
        /// </summary>
        private Vector2 lastAlignedSize;
        private Vector2 lastAlignedPosition;

        private readonly List<WeakReference<BufferedContainerView<Drawable>>> activeViews = new List<WeakReference<BufferedContainerView<Drawable>>>();

        private Drawable? currentContent;
        private WorkingBeatmap? currentBeatmap;
        private CancellationTokenSource? loadCancellation;

        public PanelBackdrop(float blurSigma)
        {
            RelativeSizeAxes = Axes.Both;

            InternalChild = buffered = new BufferedContainer(cachedFrameBuffer: true)
            {
                // Anchor/Origin TopLeft con Axes.None: lo posicionamos y dimensionamos igual que el
                // wallpaper real (que vive en ParallaxContainer). Al mover solo Position durante el
                // parallax del mouse, el FBO cacheado NO se redibuja nunca (0 pasadas de blur).
                RelativeSizeAxes = Axes.None,
                Anchor = Anchor.TopLeft,
                Origin = Anchor.TopLeft,
                // Keep full 0.5x frost sharpness in normal mode (0 FBO redraws/frame in steady state);
                // only downscale to 0.25x when LightweightInterface / PotatoMode is active.
                BlurSigma = new Vector2(LightweightInterface.Active ? blurSigma * 0.5f : blurSigma),
                FrameBufferScale = new Vector2(LightweightInterface.Active ? 0.25f : 0.5f),
                RedrawOnScale = false,
                ReleaseFrameBufferWhenNotDrawn = true,
                // renderiza el buffer pero no pinta nada en pantalla (wallpaper real intacto)
                AlwaysPresent = true,
                Alpha = 0f,
                Child = new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Children = new Drawable[]
                    {
                        // fondo base oscuro: si el mapa no tiene imagen, el frost queda oscuro en vez del
                        // gradiente default brillante de lazer.
                        new Box { RelativeSizeAxes = Axes.Both, Colour = new Color4(20, 20, 25, 255) },
                        spriteContainer = new Container { RelativeSizeAxes = Axes.Both },
                        // dim general: mantiene el frost siempre subdued, nunca revienta de brillo.
                        new Box { RelativeSizeAxes = Axes.Both, Colour = Color4.Black, Alpha = 0.35f },
                    },
                },
            };
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            working.BindValueChanged(updateBackground, true);
        }

        private void updateBackground(ValueChangedEvent<WorkingBeatmap> e)
        {
            var beatmap = e.NewValue;

            if (currentBeatmap != null && beatmap != null && currentBeatmap.BeatmapInfo.BackgroundEquals(beatmap.BeatmapInfo))
                return;

            currentBeatmap = beatmap;

            loadCancellation?.Cancel();
            loadCancellation = null;

            var previous = currentContent;
            currentContent = null;

            if (beatmap == null || string.IsNullOrEmpty(beatmap.Metadata?.BackgroundFile))
            {
                if (previous != null)
                {
                    previous.FadeOut(300, Easing.OutQuint).Expire();
                    redrawUntil = Time.Current + 320;
                }
                else
                {
                    // Initial empty background needs at least one redraw of the dark base box.
                    buffered.ForceRedraw();
                }

                return;
            }

            redrawUntil = Time.Current + 320;

            var newSprite = new BeatmapBackgroundSprite(beatmap)
            {
                RelativeSizeAxes = Axes.Both,
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                FillMode = FillMode.Stretch,
                Alpha = 0f,
            };
            currentContent = newSprite;

            var cts = loadCancellation = new CancellationTokenSource();

            // GetBackground() (disco + upload de textura) corre en el hilo async, no traba el update thread.
            LoadComponentAsync(newSprite, loaded =>
            {
                if (cts.IsCancellationRequested)
                {
                    loaded.Dispose();
                    return;
                }

                foreach (var child in spriteContainer)
                {
                    if (child.LifetimeEnd == double.MaxValue)
                        child.FadeOut(300, Easing.OutQuint).Expire();
                }

                spriteContainer.Add(loaded);
                loaded.FadeIn(300, Easing.OutQuint);
                lastAlignedSize = default;

                // La carga es async: cuando termina, la ventana que abrimos al pedir el mapa ya
                // pudo haberse cerrado. La reabrimos desde ahora, que es cuando arranca el fade.
                redrawUntil = Time.Current + 320;
            }, cts.Token);
        }

        protected override void Dispose(bool isDisposing)
        {
            loadCancellation?.Cancel();
            loadCancellation = null;
            base.Dispose(isDisposing);
        }

        protected override void Update()
        {
            base.Update();

            // Con el buffer cacheado nada de adentro lo invalida solo: ni el sprite entrando por
            // LoadComponentAsync, ni su fade. Lo pedimos a mano mientras el contenido se mueve.
            //
            // Ojo con el orden: Update() del padre corre antes del UpdateSubTree de los hijos, asi
            // que el ForceRedraw de este cuadro habilita el update de los hijos a tiempo. Sin eso
            // el fade quedaria congelado, porque con el buffer cacheado los hijos ni se actualizan.
            bool resized = !Precision.AlmostEquals(DrawSize, lastDrawSize, 1f);
            if (resized)
                lastDrawSize = DrawSize;

            // Si la geometria del wallpaper cambio (parallax, transicion de pantalla, resize),
            // el frost cacheado quedo sampleado en la posicion vieja: hay que rehacerlo.
            if (alignToRealBackground())
                resized = true;

            // El resize deberia invalidar solo, pero con RedrawOnScale = false el framework
            // des-escala el tamanio antes de compararlo, asi que no me confio y lo pido igual.
            if (resized || Time.Current < redrawUntil)
                buffered.ForceRedraw();
        }

        /// <summary>
        /// Le copia al sprite de esta copia la geometria EXACTA del wallpaper de verdad.
        /// </summary>
        /// <remarks>
        /// Sin esto los dos hacen su propio FillMode.Fill contra cajas distintas y nunca
        /// coinciden. El wallpaper vive adentro del ParallaxContainer, que le suma una escala
        /// de 1.02 y lo mueve con el mouse, arriba de la escala de BackgroundScreen.Update, y
        /// encima su caja va estirada hacia arriba por BackgroundTopExtension. Esta copia no
        /// tiene nada de eso: su caja es la pantalla pelada.
        ///
        /// El resultado era que cada mapa se desalineaba distinto segun su aspect ratio. Los
        /// mas anchos que la caja cortan por alto y los mas altos por ancho, asi que segun de
        /// que lado del limite caiga la imagen, la diferencia cambia hasta de naturaleza: por
        /// eso algunos parecian encajar y la mayoria no.
        ///
        /// En vez de replicar esa cadena de transformaciones a mano (y tener que actualizarla
        /// cada vez que upstream toque una), le copiamos el quad ya calculado. Cualquier cosa
        /// que le pase al wallpaper la seguimos gratis.
        /// </remarks>
        /// <returns>true si la geometria cambio respecto del cuadro anterior.</returns>
        private bool alignToRealBackground()
        {
            var real = (backgroundStack?.CurrentScreen as BackgroundScreenBeatmap)?.BackgroundSprite;

            // Sin fondo real (transiciones de pantalla, test scenes, o todavia cargando):
            // cubrir la pantalla entera para que el fondo base oscuro llene todos los paneles.
            if (real == null || !real.IsLoaded || currentContent is not Drawable sprite || !sprite.IsLoaded)
            {
                if (DrawSize.X <= 0 || DrawSize.Y <= 0)
                    return false;

                bool fallbackSizeChanged = !Precision.AlmostEquals(DrawSize, lastAlignedSize, 1f);
                if (fallbackSizeChanged || !Precision.AlmostEquals(Vector2.Zero, lastAlignedPosition, 0.01f))
                {
                    lastAlignedPosition = Vector2.Zero;
                    buffered.Position = Vector2.Zero;
                    invalidateActiveViews();
                }

                if (fallbackSizeChanged)
                {
                    lastAlignedSize = DrawSize;
                    buffered.Size = DrawSize;
                    return true;
                }

                return false;
            }

            var quad = real.ScreenSpaceDrawQuad;
            var topLeft = ToLocalSpace(quad.TopLeft);
            var targetSize = ToLocalSpace(quad.BottomRight) - topLeft;

            if (targetSize.X <= 0 || targetSize.Y <= 0)
                return false;

            // Parallax del mouse: trasladamos buffered.Position 1:1 en cada cuadro y solo invalidamos
            // el DrawNode de las vistas (SynchronisedDrawQuad lee buffered.ScreenSpaceDrawQuad).
            // El FBO cacheado NO se redibuja ni se re-blurea salvo que cambie el TAMANIO real.
            bool posChanged = !Precision.AlmostEquals(topLeft, lastAlignedPosition, 0.01f);
            bool sizeChanged = !Precision.AlmostEquals(targetSize, lastAlignedSize, 1f);

            if (posChanged)
            {
                lastAlignedPosition = topLeft;
                buffered.Position = topLeft;
            }

            if (sizeChanged)
            {
                lastAlignedSize = targetSize;
                buffered.Size = targetSize;
            }

            if (posChanged || sizeChanged)
                invalidateActiveViews();

            return sizeChanged;
        }

        private void invalidateActiveViews()
        {
            for (int i = activeViews.Count - 1; i >= 0; i--)
            {
                if (activeViews[i].TryGetTarget(out var view))
                    view.Invalidate(Invalidation.DrawNode);
                else
                    activeViews.RemoveAt(i);
            }
        }

        public BufferedContainerView<Drawable> CreateView()
        {
            var view = buffered.CreateView();
            view.SynchronisedDrawQuad = true;
            view.DisplayOriginalEffects = true; // dibujar el buffer YA blureado
            activeViews.Add(new WeakReference<BufferedContainerView<Drawable>>(view));
            return view;
        }
    }

    /// <summary>
    /// Provee vistas del <see cref="PanelBackdrop"/> compartido a los paneles del carousel.
    /// Cacheado por <see cref="SongSelect"/> solo con el tema glass activo (si no, se resuelve null).
    /// </summary>
    public interface IPanelBackdrop
    {
        BufferedContainerView<Drawable> CreateView();
    }
}
