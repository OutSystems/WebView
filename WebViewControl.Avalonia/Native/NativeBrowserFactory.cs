using System;
using System.Runtime.InteropServices;
#if !WPF
using WebViewControl.Native.Mac;
#endif
#if WEBVIEW2
using WebViewControl.Native.Win;
#endif

namespace WebViewControl.Native {

    internal static class NativeBrowserFactory {

        public static INativeBrowser Create(INativeBrowserOwner owner) {
#if !WPF
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                return new MacBrowser(owner);
            }
#endif
#if WEBVIEW2
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                return new WinBrowser(owner);
            }
#endif
            throw new PlatformNotSupportedException($"There is no native web view implementation for {RuntimeInformation.OSDescription}.");
        }

        /// <summary>
        /// Runs a slice of the application's event loop, see <see cref="WebView.WaitForResult{T}"/>.
        /// </summary>
        public static void ProcessEvents(int milliseconds) {
#if !WPF
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                MacEventLoop.ProcessEvents(milliseconds);
                return;
            }
#endif
#if WEBVIEW2
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                WinEventLoop.ProcessEvents(milliseconds);
                return;
            }
#endif
            System.Threading.Thread.Sleep(milliseconds);
        }
    }
}
