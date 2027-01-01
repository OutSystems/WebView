using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WebViewControl {

    internal static class UrlHelper {

        private const string ChromeInternalProtocol = "devtools:";

        public const string AboutBlankUrl = "about:blank";

        public static ResourceUrl DefaultLocalUrl = new ResourceUrl(ResourceUrl.LocalScheme, "index.html");

        public static bool IsChromeInternalUrl(string url) {
            return url != null && url.StartsWith(ChromeInternalProtocol, StringComparison.InvariantCultureIgnoreCase);
        }

        public static bool IsInternalUrl(string url) {
            return IsChromeInternalUrl(url) || url.StartsWith(DefaultLocalUrl.ToString(), StringComparison.InvariantCultureIgnoreCase);
        }

        /// <summary>
        /// The part of an address that can be reported (messages that reach the handlers of the application, logs and telemetry): its origin.
        /// The path, the query string and the fragment can carry tokens or user data, and the content of a data: address is the page itself.
        /// </summary>
        public static string GetOriginToReport(string url) {
            if (string.IsNullOrEmpty(url)) {
                return string.Empty;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
                return "unknown";
            }
            if (string.IsNullOrEmpty(uri.Host)) {
                return uri.Scheme + ":"; // data:, about:, file:...
            }
            return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
        }

        /// <summary>
        /// Whether two addresses are the same page, as a web view reports them: it gives the canonical form of the address it was asked for
        /// (a lowercase host, a slash after it, the default port removed).
        /// </summary>
        public static bool IsSameAddress(string url, string otherUrl) {
            if (url == null || otherUrl == null) {
                return false;
            }
            if (url == otherUrl) {
                return true;
            }
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && Uri.TryCreate(otherUrl, UriKind.Absolute, out var otherUri) &&
                   uri.AbsoluteUri == otherUri.AbsoluteUri;
        }

        public static void OpenInExternalBrowser(string url) {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                Process.Start("explorer", "\"" + url + "\"");
            } else {
                Process.Start("open", url);
            }
        }
    }
}
