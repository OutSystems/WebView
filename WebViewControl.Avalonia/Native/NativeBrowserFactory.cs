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
        /// The version of the web view runtime of the OS that is used (WebView2 runtime on Windows, WebKit on macOS), for diagnostics.
        /// Never throws: when it cannot be read the text says so.
        /// </summary>
        public static string GetRuntimeVersion() {
            try {
#if !WPF
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                    return MacBrowser.GetRuntimeVersion();
                }
#endif
#if WEBVIEW2
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                    return WinBrowser.GetRuntimeVersion();
                }
#endif
                return "not supported on " + RuntimeInformation.OSDescription;
            } catch (Exception e) {
                return "unknown (" + e.GetType().Name + ": " + e.Message + ")";
            }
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
