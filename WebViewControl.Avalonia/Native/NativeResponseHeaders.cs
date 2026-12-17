using System;
using System.Collections.Specialized;

namespace WebViewControl.Native {

    /// <summary>
    /// Builds the headers of the responses to the resources requested through the custom schemes (shared by all the native backends).
    /// </summary>
    internal static class NativeResponseHeaders {

        /// <param name="requestOrigin">The Origin header of the request, if any.</param>
        public static NameValueCollection Build(ResourceResponse response, int status, int contentLength, string requestOrigin = null) {
            var headers = new NameValueCollection();

            // pages from a scheme are cross origin to the other schemes (module scripts, fetch, ...): only they can read the responses, a page
            // of another origin (a third party frame, a web site that was navigated to) cannot
            if (IsApplicationOrigin(requestOrigin)) {
                headers["Access-Control-Allow-Origin"] = requestOrigin;
                headers["Vary"] = "Origin";
                headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                headers["Access-Control-Allow-Headers"] = "*";
            }

            if (response?.Headers != null) {
                foreach (var key in response.Headers.AllKeys) {
                    headers[key] = response.Headers[key];
                }
            }
            if (status != 204 && status != 404) {
                headers["Content-Type"] = GetContentType(response?.MimeType);
            }
            headers["Content-Length"] = contentLength.ToString();
            return headers;
        }

        /// <summary>
        /// True for the origin of a page served by one of the application schemes (embedded, custom, local).
        /// </summary>
        public static bool IsApplicationOrigin(string origin) {
            if (string.IsNullOrEmpty(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)) {
                return false;
            }
            return uri.Scheme == ResourceUrl.EmbeddedScheme || uri.Scheme == ResourceUrl.CustomScheme || uri.Scheme == ResourceUrl.LocalScheme;
        }

        public static string GetContentType(string mimeType) {
            if (string.IsNullOrEmpty(mimeType)) {
                return "application/octet-stream";
            }
            var isText = mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mimeType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
            return isText && !mimeType.Contains("charset", StringComparison.OrdinalIgnoreCase) ? mimeType + "; charset=utf-8" : mimeType;
        }
    }
}
