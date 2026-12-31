using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace WebViewControl.Native {

    /// <summary>
    /// The stylesheets and fonts of another origin (a CDN) that a page of the application loads are refused by the browser unless the server
    /// sends a CORS header. When the web security of the view is disabled (<see cref="WebView.IsSecurityDisabled"/>) they are fetched here and
    /// served with <c>Access-Control-Allow-Origin: *</c>, so that the same origin policy of the browser stays on for everything else
    /// (frames, scripts, requests of the page).
    /// </summary>
    internal static class CorsResourceFetcher {

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        private static readonly HttpClient StrictClient = CreateClient(ignoreCertificateErrors: false);
        private static readonly HttpClient LenientClient = CreateClient(ignoreCertificateErrors: true);

        // the headers that describe the connection or the encoding of the original response: the content is served decoded, and in one piece
        private static readonly string[] ResponseHeadersNotCopied = { "Content-Encoding", "Content-Length", "Transfer-Encoding", "Connection", "Content-Type", "Keep-Alive", "Access-Control-Allow-Origin" };

        // the headers that the client sets itself
        private static readonly string[] RequestHeadersNotCopied = { "Host", "Connection", "Content-Length", "Transfer-Encoding", "Accept-Encoding", "Expect", "Keep-Alive", "Upgrade" };

        private static HttpClient CreateClient(bool ignoreCertificateErrors) {
            var handler = new HttpClientHandler {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false, // the cookies are the ones of the request
                DefaultProxyCredentials = CredentialCache.DefaultCredentials
            };
            if (ignoreCertificateErrors) {
                handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            }
            return new HttpClient(handler) { Timeout = Timeout };
        }

        /// <summary>
        /// Whether a request that the application did not serve is fetched here: only the stylesheets and the fonts, loaded with GET from the web.
        /// </summary>
        public static bool ShouldFetch(string url, string method, ResourceType resourceType) {
            return string.Equals(method ?? "GET", "GET", StringComparison.OrdinalIgnoreCase)
                && (resourceType == ResourceType.Stylesheet || resourceType == ResourceType.FontResource)
                && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        /// <summary>
        /// Whether the answer of the fetch is served to the page. Only a success is: any other status (a proxy that asks for credentials, an error page) is left to the
        /// browser, which loads the request itself, with the proxy authentication and the error handling of the view.
        /// </summary>
        public static bool ShouldServe(ResourceResponse response) {
            return response != null && response.StatusCode >= 200 && response.StatusCode < 300;
        }

        /// <summary>
        /// Fetches the resource (with the headers of the request of the page, but the ones of the connection) and answers it as it is, plus the CORS header.
        /// </summary>
        public static async Task<ResourceResponse> FetchAsync(string url, NameValueCollection requestHeaders, bool ignoreCertificateErrors, CancellationToken cancellation = default) {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url)) {
                if (requestHeaders != null) {
                    foreach (var name in requestHeaders.AllKeys.Where(key => !string.IsNullOrEmpty(key) && !RequestHeadersNotCopied.Contains(key, StringComparer.OrdinalIgnoreCase))) {
                        request.Headers.TryAddWithoutValidation(name, requestHeaders[name]);
                    }
                }

                var client = ignoreCertificateErrors ? LenientClient : StrictClient;
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false)) {
                    var content = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

                    var headers = new NameValueCollection();
                    foreach (var header in response.Headers.Concat(response.Content.Headers)) {
                        if (!ResponseHeadersNotCopied.Contains(header.Key, StringComparer.OrdinalIgnoreCase)) {
                            headers[header.Key] = string.Join(", ", header.Value);
                        }
                    }
                    headers["Access-Control-Allow-Origin"] = "*";

                    return new ResourceResponse {
                        StatusCode = (int)response.StatusCode,
                        MimeType = response.Content.Headers.ContentType?.ToString(),
                        Headers = headers,
                        Content = new MemoryStream(content)
                    };
                }
            }
        }
    }
}
