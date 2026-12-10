using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace WebViewControl.Native {

    /// <summary>
    /// Avalonia control that hosts the native web view (as a child of the window's native view).
    /// </summary>
    internal sealed class NativeBrowserHost : NativeControlHost {

        private readonly WebView owner;
        private readonly INativeBrowser browser;

        public NativeBrowserHost(WebView owner, INativeBrowser browser) {
            this.owner = owner;
            this.browser = browser;
        }

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent) {
            // the browser might have been created already (preloaded views), in that case the existing view is just attached
            owner.EnsureBrowserCreated(800, 600);
            if (FindBackgroundColor() is { } background) {
                browser.SetHostBackgroundColor(background);
            }
            browser.OnHostBoundsChanged(Bounds.Width, Bounds.Height, this.GetVisualRoot()?.RenderScaling ?? 1.0);
            var (handle, descriptor) = browser.CreateHostHandle(parent.Handle);
            return new PlatformHandle(handle, descriptor);
        }

        /// <summary>
        /// The first solid background found going up from this control: what the user sees behind the web view until it has drawn.
        /// </summary>
        private System.Drawing.Color? FindBackgroundColor() {
            foreach (var ancestor in this.GetVisualAncestors()) {
                IBrush background = ancestor switch {
                    Border border => border.Background,
                    TemplatedControl templated => templated.Background,
                    Panel panel => panel.Background,
                    _ => null
                };
                if (background is ISolidColorBrush { Color.A: > 0 } solid) {
                    return System.Drawing.Color.FromArgb(255, solid.Color.R, solid.Color.G, solid.Color.B);
                }
            }
            return null;
        }

        private TopLevel topLevel;

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            // a change of the monitor scaling does not necessarily change the bounds, the browser has to be told anyway
            topLevel = TopLevel.GetTopLevel(this);
            if (topLevel != null) {
                topLevel.ScalingChanged += OnScalingChanged;
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            if (topLevel != null) {
                topLevel.ScalingChanged -= OnScalingChanged;
                topLevel = null;
            }
            base.OnDetachedFromVisualTree(e);
        }

        private void OnScalingChanged(object sender, System.EventArgs e) {
            browser.OnHostBoundsChanged(Bounds.Width, Bounds.Height, topLevel?.RenderScaling ?? 1.0);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);

            if (change.Property == BoundsProperty) {
                browser.OnHostBoundsChanged(Bounds.Width, Bounds.Height, this.GetVisualRoot()?.RenderScaling ?? 1.0);
            }
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control) {
            // the native view is owned by the browser, it can be attached again later. It is released when the web view is disposed.
            browser.OnHostDetached();
        }
    }
}
