using System;
using System.Collections.Specialized;

namespace WebViewControl.Native {

    /// <summary>
    /// Builds the headers of the responses to the resources requested through the custom schemes (shared by all the native backends).
    /// </summary>
    internal static class NativeResponseHeaders {

        public static NameValueCollection Build(ResourceResponse response, int status, int contentLength) {
            var headers = new NameValueCollection();

            // pages from a scheme are cross origin to the other schemes (module scripts, fetch, ...)
            headers["Access-Control-Allow-Origin"] = "*";
            headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            headers["Access-Control-Allow-Headers"] = "*";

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

        public static string GetContentType(string mimeType) {
            if (string.IsNullOrEmpty(mimeType)) {
                return "application/octet-stream";
            }
            var isText = mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mimeType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
            return isText && !mimeType.Contains("charset", StringComparison.OrdinalIgnoreCase) ? mimeType + "; charset=utf-8" : mimeType;
        }
    }
}
