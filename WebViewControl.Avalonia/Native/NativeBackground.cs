using System.Drawing;

namespace WebViewControl.Native {

    /// <summary>
    /// What the native views show before the page paints its first frame (a view that was just created or hosted, a document that is loading).
    /// WebView2 fills its surface with the DefaultBackgroundColor, and WKWebView with white unless it does not draw a background of its own,
    /// so with a dark theme a white view flashes. The rule is the same in both backends: <see cref="GlobalSettings.BackgroundColor"/> is what
    /// shows until the first frame, and the color found around the host (<see cref="INativeBrowser.SetHostBackgroundColor"/>) is what is behind the view.
    /// </summary>
    internal static class NativeBackground {

        /// <summary>
        /// True when the configured background is not the default white: the native view must then show it (or what is behind it) instead of
        /// its own default white until the page has painted.
        /// </summary>
        public static bool IsCustom(Color color) => color.ToArgb() != Color.White.ToArgb();
    }
}
