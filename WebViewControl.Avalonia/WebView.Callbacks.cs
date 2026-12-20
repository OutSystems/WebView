using System;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WebViewControl.Native;

namespace WebViewControl {

    partial class WebView {

        // ---- resources -----------------------------------------------------------------------------------------------

        void INativeBrowserOwner.OnResourceRequested(ResourceRequest request) {
            if (isDisposing) {
                request.Complete(null);
                return;
            }

            if (request.Url == DefaultLocalUrl) {
                // the html set with LoadHtml
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(htmlToLoad ?? string.Empty);
                request.Complete(new ResourceResponse { MimeType = "text/html", Content = new MemoryStream(bytes) });
                return;
            }

            // the handlers can be slow (and can block waiting for the UI thread), do not run them in the UI thread
            Task.Run(async () => {
                ResourceResponse response = null;
                try {
                    var resourceHandler = new ResourceHandler(request.Method, request.Url, GetRequestUrl(request.Url, request.ResourceType), request.Headers, e => ForwardUnhandledAsyncException(e));
                    await HandleResourceRequest(resourceHandler).ConfigureAwait(false);
                    if (resourceHandler.Handled) {
                        response = await CreateResponseAsync(resourceHandler, redirectsFollowed: 0).ConfigureAwait(false);
                    }
                } catch (Exception e) {
                    ForwardUnhandledAsyncException(e);
                } finally {
                    // the request is waiting for the answer, whatever happened
                    request.Complete(response);
                }
            });
        }

        private async Task HandleResourceRequest(ResourceHandler resourceHandler) {
            void TriggerBeforeResourceLoadEvent() {
                var beforeResourceLoad = BeforeResourceLoad;
                if (beforeResourceLoad != null) {
                    ExecuteWithAsyncErrorHandling(() => beforeResourceLoad(resourceHandler));
                }
            }

            if (Uri.TryCreate(resourceHandler.Url, UriKind.Absolute, out var url) && url.Scheme == ResourceUrl.EmbeddedScheme) {
                var urlWithoutQuery = new UriBuilder(url);
                if (!string.IsNullOrEmpty(url.Query)) {
                    urlWithoutQuery.Query = string.Empty;
                }

                ExecuteWithAsyncErrorHandling(() => resourceHandler.LoadEmbeddedResource(urlWithoutQuery.Uri));

                TriggerBeforeResourceLoadEvent();

                await resourceHandler.WaitForAsyncResponsesAsync().ConfigureAwait(false);

                if (resourceHandler.Handled || IgnoreMissingResources) {
                    return;
                }

                // the reason is traced and goes with the exception when nobody handles the failure; the event gets the url alone, as applications compare and show it
                var reason = ResourcesManager.DescribeMissingResource(urlWithoutQuery.Uri);
                NativeTrace.Write($"embedded resource not found: {url}: {reason}");

                var resourceLoadFailed = ResourceLoadFailed;
                if (resourceLoadFailed != null) {
                    resourceLoadFailed(url.ToString());
                } else {
                    ForwardUnhandledAsyncException(new InvalidOperationException($"Resource not found: {url} ({reason})"));
                }
            } else {
                TriggerBeforeResourceLoadEvent();
                await resourceHandler.WaitForAsyncResponsesAsync().ConfigureAwait(false);
            }
        }

        private const int MaxRedirects = 10;

        // a redirected resource that does not answer must not keep the page waiting for the default 100 seconds (the time to its headers: the body takes what it takes)
        private static readonly TimeSpan RedirectTimeout = TimeSpan.FromSeconds(20);

        // One client per certificate policy and proxy credentials: the strict client never trusts an invalid certificate, and the credentials
        // of a view are only given to the proxy for that view's requests. The clients live as long as the process, like the static ones would.
        private static readonly ConcurrentDictionary<(bool IgnoreCertificateErrors, string ProxyUserName, string ProxyPassword), HttpClient> RedirectsHttpClients =
            new ConcurrentDictionary<(bool, string, string), HttpClient>();

        private HttpClient GetRedirectsHttpClient() {
            var proxyAuthentication = ProxyAuthentication;
            var key = (IgnoreCertificateErrors, proxyAuthentication?.UserName, proxyAuthentication?.Password);
            return RedirectsHttpClients.GetOrAdd(key, k => {
                var handler = new HttpClientHandler();
                if (k.IgnoreCertificateErrors) {
                    handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
                }
                if (k.ProxyUserName != null) {
                    // the system proxy, as the web view uses it, with the credentials that the view gives to its proxy
                    handler.DefaultProxyCredentials = new NetworkCredential(k.ProxyUserName, k.ProxyPassword);
                }
                return new HttpClient(handler) { Timeout = RedirectTimeout };
            });
        }

        private async Task<ResourceResponse> CreateResponseAsync(ResourceHandler resourceHandler, int redirectsFollowed) {
            if (string.IsNullOrEmpty(resourceHandler.RedirectUrl)) {
                return new ResourceResponse {
                    MimeType = resourceHandler.MimeType,
                    Headers = resourceHandler.ResponseHeaders,
                    Content = resourceHandler.Response,
                    AutoDisposeContent = resourceHandler.AutoDisposeStream
                };
            }

            // A redirect wins over a response that was also set.
            if (resourceHandler.AutoDisposeStream) {
                resourceHandler.Response?.Dispose();
            }

            if (redirectsFollowed >= MaxRedirects) {
                throw new InvalidOperationException($"Too many redirects loading {resourceHandler.Url}");
            }

            var target = resourceHandler.RedirectUrl;
            if (!Uri.TryCreate(target, UriKind.Absolute, out var targetUri)) {
                throw new InvalidOperationException($"Invalid redirect url '{target}' loading {resourceHandler.Url}");
            }

            if (targetUri.Scheme == Uri.UriSchemeHttp || targetUri.Scheme == Uri.UriSchemeHttps) {
                if (browser.FollowsSchemeRedirects) {
                    // the web view loads the target itself, with its cookies, its proxy and the origin of the target
                    var headers = new NameValueCollection { ["Location"] = targetUri.AbsoluteUri };
                    return new ResourceResponse { StatusCode = 302, Headers = headers };
                }

                // The web view does not follow the redirect: the target is fetched here and served in place of the original url (so it has the
                // origin of the application, and not the cookies of the view).
                HttpResponseMessage httpResponse;
                try {
                    httpResponse = await GetRedirectsHttpClient().GetAsync(targetUri, HttpCompletionOption.ResponseHeadersRead, AsyncCancellationTokenSource.Token).ConfigureAwait(false);
                } catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !AsyncCancellationTokenSource.IsCancellationRequested)) {
                    // the target cannot be reached (offline, the server is stopped) or does not answer in time: a failed resource, not an unhandled exception
                    NativeTrace.Write($"the redirect to {targetUri} failed: {e.Message}");
                    return new ResourceResponse { StatusCode = e is HttpRequestException ? 502 : 504 };
                }
                using (httpResponse) {
                    if (!httpResponse.IsSuccessStatusCode) {
                        // only the status: what a failing server or proxy answers (a 407 page...) must not be served with the origin of the application
                        NativeTrace.Write($"the redirect to {targetUri} answered {(int)httpResponse.StatusCode}");
                        return new ResourceResponse { StatusCode = (int)httpResponse.StatusCode };
                    }
                    var content = await httpResponse.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return new ResourceResponse {
                        StatusCode = (int)httpResponse.StatusCode,
                        MimeType = httpResponse.Content.Headers.ContentType?.ToString(),
                        Content = new MemoryStream(content),
                        AutoDisposeContent = true
                    };
                }
            }

            // embedded, custom, ... urls go through the resources pipeline again
            var redirectHandler = new ResourceHandler(resourceHandler.Method, target, GetRequestUrl(target, ResourceType.Unknown), resourceHandler.GetHeaderMap(), e => ForwardUnhandledAsyncException(e));
            await HandleResourceRequest(redirectHandler).ConfigureAwait(false);
            return redirectHandler.Handled ? await CreateResponseAsync(redirectHandler, redirectsFollowed + 1).ConfigureAwait(false) : null;
        }

        // ---- navigation ----------------------------------------------------------------------------------------------

        bool INativeBrowserOwner.OnNavigating(string url, string method, bool isMainFrame, bool isBackForward) {
            if (isDisposing || url == null || UrlHelper.IsInternalUrl(url)) {
                return false;
            }

            if (IsHistoryDisabled && isBackForward) {
                return true;
            }

            var beforeNavigate = BeforeNavigate;
            if (beforeNavigate != null) {
                var request = new Request(method, url, GetRequestUrl(url, ResourceType.Unknown), null, isMainFrame);
                ExecuteWithAsyncErrorHandling(() => beforeNavigate(request));
                return request.Canceled;
            }

            return false;
        }

        void INativeBrowserOwner.OnFocusLeft() {
            if (!isDisposing) {
                ExecuteWithAsyncErrorHandling(OnLostFocus);
            }
        }

        void INativeBrowserOwner.OnNavigationCommitted(string url) {
            RefreshPageState();
            // the previous document is gone
            HandleContextReleased();
        }

        void INativeBrowserOwner.OnNavigationFinished(string url) {
            RefreshPageState();
            if (url == null || UrlHelper.IsChromeInternalUrl(url)) {
                return;
            }

            // (the html stays until the next load: a reload and the page that is loaded again after the browser process ended need it)

            if (Navigated != null) {
                AsyncExecuteInUI(() => Navigated?.Invoke(url, string.Empty));
            }
        }

        void INativeBrowserOwner.OnNavigationFailed(string url, int errorCode, string description) {
            if (url != null && UrlHelper.IsChromeInternalUrl(url)) {
                return;
            }


            if (LoadFailed != null) {
                AsyncExecuteInUI(() => LoadFailed?.Invoke(url, errorCode, string.Empty));
            }
        }

        void INativeBrowserOwner.OnTitleChanged(string title) {
            RefreshPageState();
            TitleChanged?.Invoke();
        }

        void INativeBrowserOwner.OnAddressChanged(string url) {
            RefreshPageState();
            AsyncExecuteInUI(() => {
                // Only the url that the page has now: a value that is already stale when this runs (the page changed its url again meanwhile,
                // e.g. two history.pushState in a row) differs from the current url, so setting it would navigate back to it.
                if (!isDisposing && browser.Address == url) {
                    Address = url;
                }
            });
        }

        // how many times the process of this view ended: a page that crashes in a loop is not a single event
        private int processTerminationCount;

        // the origin of the page, unless the details of the termination carry it already (the browser process of WebView2 ended: its web view is gone)
        private string DescribePageOrigin() {
            var origin = UrlHelper.GetOriginToReport(browser.Address);
            return string.IsNullOrEmpty(origin) ? string.Empty : $"page origin '{origin}'; ";
        }

        void INativeBrowserOwner.OnProcessTerminated(ProcessTerminationReason reason, string details) {
            RefreshPageState(); // what the web view reports now (nothing, when it is released): not the page that ended
            // scripts that were running will never complete
            HandleContextReleased();
            // and the ones that were waiting to be sent were for the page that is gone: they must not run in the next one
            FailQueuedScripts(new JavascriptException("ContextReleased", "The process of the page ended before the script was run"));

            var crashCount = Interlocked.Increment(ref processTerminationCount);
            var message = $"WebView render process terminated ({reason}; {details}; {DescribePageOrigin()}{NativeRuntimeVersion}; termination {crashCount} of this view)";
            Exception exception;
            switch (reason) {
                case ProcessTerminationReason.Killed:
                    exception = new RenderProcessKilledException(message, isDisposing);
                    break;
                case ProcessTerminationReason.OutOfMemory:
                    exception = new RenderProcessOutOfMemoryException(message);
                    break;
                default:
                    exception = new RenderProcessCrashedException(message);
                    break;
            }
            ForwardUnhandledAsyncException(exception);
        }

        bool INativeBrowserOwner.OnPopupRequested(string url) {
            if (url == null || !Uri.IsWellFormedUriString(url, UriKind.Absolute)) {
                return false;
            }

            try {
                var popupOpening = PopupOpening;
                if (popupOpening != null) {
                    popupOpening(url);
                } else {
                    UrlHelper.OpenInExternalBrowser(url);
                }
            } catch (Exception e) {
                // do not blow in the users face, but do not hide the failure either: the native web views never open the popup themselves
                ForwardUnhandledAsyncException(e);
                return false;
            }
            return true;
        }

        bool INativeBrowserOwner.OnJavascriptDialog(JavascriptDialogKind kind, string message, string defaultValue, Action<bool, string> complete) {
            var javascriptDialogShown = JavacriptDialogShown;
            if (javascriptDialogShown == null) {
                return false;
            }

            javascriptDialogShown(message, () => complete(true, string.Empty));
            return true;
        }

        void INativeBrowserOwner.OnError(Exception exception) {
            ForwardUnhandledAsyncException(exception);
        }

        void INativeBrowserOwner.OnBrowserCreationFailed(Exception exception) {
            RunInUI(() => FailPendingWork(exception));
        }

        bool INativeBrowserOwner.OnAuthenticationRequested(bool isProxy, string host, int port, string realm, out string userName, out string password) {
            // the proxy authentication is provided to every authentication request
            var credentials = ProxyAuthentication;
            userName = credentials?.UserName;
            password = credentials?.Password;
            return credentials != null;
        }

        bool INativeBrowserOwner.OnCertificateError(string host) => IgnoreCertificateErrors;

        bool INativeBrowserOwner.IgnoreCertificateErrors => IgnoreCertificateErrors;
    }

    internal static class ResourceHandlerExtensions {

        public static void LoadEmbeddedResource(this ResourceHandler resourceHandler, Uri url) {
            var stream = ResourcesManager.TryGetResource(url, true, out string extension);

            if (stream != null) {
                resourceHandler.RespondWith(stream, extension);
            }
        }
    }
}
