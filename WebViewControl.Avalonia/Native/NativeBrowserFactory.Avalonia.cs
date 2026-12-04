using System.Runtime.InteropServices;
using WebViewControl.Native.Mac;

namespace WebViewControl.Native {

    // The backends of the Avalonia control: macOS (WKWebView), next to the one of Windows that is shared with the WPF control.
    // Excluded from the WPF project, which has no macOS backend.
    internal static partial class NativeBrowserFactory {

        static partial void CreatePlatformBrowser(INativeBrowserOwner owner, ref INativeBrowser browser) {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                browser = new MacBrowser(owner);
            }
        }

        static partial void GetPlatformRuntimeVersion(ref string version) {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                version = MacBrowser.GetRuntimeVersion();
            }
        }

        static partial void ProcessPlatformEvents(int milliseconds, ref bool processed) {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                MacEventLoop.ProcessEvents(milliseconds);
                processed = true;
            }
        }
    }
}
