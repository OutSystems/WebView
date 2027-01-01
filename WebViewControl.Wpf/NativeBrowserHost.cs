using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WebViewControl.Native {

    /// <summary>
    /// WPF element that hosts the native web view (a child window of the WPF window).
    /// </summary>
    internal sealed class NativeBrowserHost : HwndHost {

        private readonly WebView owner;
        private readonly INativeBrowser browser;

        public NativeBrowserHost(WebView owner, INativeBrowser browser) {
            this.owner = owner;
            this.browser = browser;
        }

        protected override HandleRef BuildWindowCore(HandleRef hwndParent) {
            // the browser might have been created already (preloaded views), in that case the existing view is just attached
            owner.EnsureBrowserCreated(800, 600);
            var (handle, _) = browser.CreateHostHandle(hwndParent.Handle);
            return new HandleRef(this, handle);
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox) {
            base.OnWindowPositionChanged(rcBoundingBox);

            // the bounding box is in device pixels, the browser expects device independent units
            var scaling = VisualTreeHelper.GetDpi(this).DpiScaleX;
            browser.OnHostBoundsChanged(rcBoundingBox.Width / scaling, rcBoundingBox.Height / scaling, scaling);
        }

        protected override void DestroyWindowCore(HandleRef hwnd) {
            // the host window is destroyed by the browser, the native view is owned by it and released when the web view is disposed
            browser.OnHostDetached();
        }
    }
}
