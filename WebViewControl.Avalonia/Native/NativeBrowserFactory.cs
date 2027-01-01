using System;
using System.Runtime.InteropServices;
#if WEBVIEW2
using WebViewControl.Native.Win;
#endif

namespace WebViewControl.Native {

    /// <summary>
    /// Creates the native web view of the operating system. The backends that exist depend on the UI framework (the WPF control has no macOS
    /// one): the Avalonia project says which in its <c>NativeBrowserFactory.Avalonia.cs</c> (macOS); the WPF project excludes that file and implements none, so only the Windows branch runs there.
    /// </summary>
    internal static partial class NativeBrowserFactory {

        /// <summary>The backend of the operating system that only some UI frameworks have (macOS), or null.</summary>
        static partial void CreatePlatformBrowser(INativeBrowserOwner owner, ref INativeBrowser browser);

        /// <summary>The version of the web view runtime of the operating system that only some UI frameworks have (macOS), or null.</summary>
        static partial void GetPlatformRuntimeVersion(ref string version);

        /// <summary>Runs a slice of the event loop of the operating system that only some UI frameworks have (macOS). True when it did.</summary>
        static partial void ProcessPlatformEvents(int milliseconds, ref bool processed);

        public static INativeBrowser Create(INativeBrowserOwner owner) {
            INativeBrowser browser = null;
            CreatePlatformBrowser(owner, ref browser);
            if (browser != null) {
                return browser;
            }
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
                string version = null;
                GetPlatformRuntimeVersion(ref version);
                if (version != null) {
                    return version;
                }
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
        /// False when the application is quitting, and waiting for anything else is pointless.
        /// </summary>
        public static bool ProcessEvents(int milliseconds) {
            var processed = false;
            ProcessPlatformEvents(milliseconds, ref processed);
            if (processed) {
                return true;
            }
#if WEBVIEW2
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                return WinEventLoop.ProcessEvents(milliseconds);
            }
#endif
            System.Threading.Thread.Sleep(milliseconds);
            return true;
        }
    }
}
