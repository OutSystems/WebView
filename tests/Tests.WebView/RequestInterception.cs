using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tests.WebView {

    public class RequestInterception : WebViewTestBase {

        private const string ResourceJs = "resource.js";

        private static string HtmlWithResource { get; } = $"<html><script src='{ResourceJs}' onerror='scriptFailed = true'></script><body>Test Page</body></html>";

        private static Stream ToStream(string str) {
            var stream = new MemoryStream();
            var writer = new StreamWriter(stream);
            writer.Write(str);
            writer.Flush();
            stream.Position = 0;
            return stream;
        }

        [Test(Description = "Resource requested is intercepted")]
        public async Task ResourceRequestIsIntercepted() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<string>();
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    taskCompletionSource.SetResult(resourceHandler.Url);
                };
                await Load(HtmlWithResource);
                var resourceRequested = await taskCompletionSource.Task;

                Assert.AreEqual("/" + ResourceJs, new Uri(resourceRequested).AbsolutePath);
            });
        }

        [Test(Description = "Resource response with a stream is loaded properly")]
        public async Task InterceptedResourceRequestIsLoaded() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<bool>();
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    resourceHandler.RespondWith(ToStream("scriptLoaded = true"), "js"); // declare x
                    taskCompletionSource.SetResult(true);
                };
                await Load(HtmlWithResource);
                await taskCompletionSource.Task;

                var loaded = await TargetView.EvaluateScript<bool>("return scriptLoaded"); // check that the value of x is what was declared before in the resource
                Assert.IsTrue(loaded);
            });
        }

        [Test(Description = "Resource request canceled is not loaded")]
        public async Task ResourceRequestIsCanceled() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<bool>();
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    resourceHandler.Cancel();
                    taskCompletionSource.SetResult(true);
                };
                await Load(HtmlWithResource);
                await taskCompletionSource.Task;

                var failed = await TargetView.EvaluateScript<bool>("return scriptFailed"); // check that the value of x is what was declared before in the resource
                Assert.IsTrue(failed);
            });
        }

        [Test(Description = "Resource request is redirected")]
        public async Task RequestRedirect() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<bool>();
                const string RedirectUrl = "anotherResource.js";

                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    var url = new Uri(resourceHandler.Url);
                    switch (url.AbsolutePath.TrimStart('/')) {
                        case ResourceJs:
                            resourceHandler.Redirect(url.GetLeftPart(UriPartial.Authority) + "/" + RedirectUrl);
                            break;
                        case RedirectUrl:
                            taskCompletionSource.SetResult(true);
                            break;
                    }
                };
                await Load(HtmlWithResource);
                var redirected = await taskCompletionSource.Task;

                Assert.IsTrue(redirected);
            });
        }

        [Test(Description = "A resource redirected to an http url gets the content of that url")]
        public async Task RequestRedirectToHttp() {
            using var server = new LocalHttpServer(200, "window.redirectedScriptRan = true;");
            await Run(async () => {
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    if (new Uri(resourceHandler.Url).AbsolutePath.TrimStart('/') == ResourceJs) {
                        resourceHandler.Redirect(server.Url);
                    }
                };
                await Load(HtmlWithResource);

                Assert.IsTrue(await TargetView.EvaluateScript<bool>("return window.redirectedScriptRan === true"), "the redirected script did not run");
            });
        }

        [Test(Description = "A redirect to an http url that answers an error keeps the error status, and the control does not serve its content with the origin of the application")]
        public async Task RequestRedirectToHttpThatFails() {
            const string ErrorContent = "the error page of the server";
            using var server = new LocalHttpServer(500, ErrorContent);
            await Run(async () => {
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    if (new Uri(resourceHandler.Url).AbsolutePath.TrimStart('/') == ResourceJs) {
                        resourceHandler.Redirect(server.Url);
                    }
                };
                await Load("<html><body></body></html>");

                var response = await TargetView.EvaluateScript<string>(
                    $"return fetch('{ResourceJs}').then(function (r) {{ return r.text().then(function (t) {{ return r.status + '|' + t; }}); }})");

                if (OperatingSystem.IsWindows()) {
                    // WebView2 follows the redirect and loads the url itself: what the server answers comes with the origin of the server
                    Assert.AreEqual("500|" + ErrorContent, response);
                } else {
                    // fetched by the control: only the status
                    Assert.AreEqual("500|", response);
                }
            });
        }

        [Test(Description = "A redirect to an http url that cannot be reached is a failed resource (502), not an unhandled exception")]
        public async Task RequestRedirectToHttpThatCannotBeReached() {
            if (OperatingSystem.IsWindows()) {
                Assert.Ignore("WebView2 follows the redirect itself: the failure is the one of the page");
            }
            string closedUrl;
            using (var server = new LocalHttpServer(200, "")) {
                closedUrl = server.Url; // the port is free again when the server is disposed
            }
            await Run(async () => {
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    if (new Uri(resourceHandler.Url).AbsolutePath.TrimStart('/') == ResourceJs) {
                        resourceHandler.Redirect(closedUrl);
                    }
                };
                await Load("<html><body></body></html>");

                var status = await TargetView.EvaluateScript<int>($"return fetch('{ResourceJs}').then(function (r) {{ return r.status; }})");

                Assert.AreEqual(502, status);
            });
        }

        [Test(Description = "A request to the web that the application serves in BeforeResourceLoad gets that content")]
        public async Task HttpRequestServedByTheApplication() {
            if (!OperatingSystem.IsWindows()) {
                Assert.Ignore("WKWebView cannot intercept http(s) requests");
            }
            using var server = new LocalHttpServer(200, "window.from = 'network';");
            await Run(async () => {
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    if (resourceHandler.Url.StartsWith(server.Url, StringComparison.OrdinalIgnoreCase)) {
                        resourceHandler.RespondWith(ToStream("window.from = 'application';"), "js");
                    }
                };
                await Load($"<html><script src='{server.Url}'></script><body></body></html>");

                Assert.AreEqual("application", await TargetView.EvaluateScript<string>("return window.from"));
            });
        }

        [Test(Description = "A request to the web that the application does not serve goes to the network")]
        public async Task HttpRequestNotServedByTheApplicationGoesToTheNetwork() {
            if (!OperatingSystem.IsWindows()) {
                Assert.Ignore("WKWebView cannot intercept http(s) requests (they always go to the network)");
            }
            using var server = new LocalHttpServer(200, "window.from = 'network';");
            await Run(async () => {
                TargetView.BeforeResourceLoad += _ => { }; // looks at it, serves nothing
                await Load($"<html><script src='{server.Url}'></script><body></body></html>");

                Assert.AreEqual("network", await TargetView.EvaluateScript<string>("return window.from"));
            });
        }

        // answers every request with the same status and content, on a free port of localhost
        private sealed class LocalHttpServer : IDisposable {

            private readonly System.Net.HttpListener listener = new System.Net.HttpListener();

            public LocalHttpServer(int status, string content) {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start();
                var port = ((System.Net.IPEndPoint) probe.LocalEndpoint).Port;
                probe.Stop();

                Url = $"http://localhost:{port}/redirected.js";
                listener.Prefixes.Add($"http://localhost:{port}/");
                listener.Start();
                Task.Run(async () => {
                    while (listener.IsListening) {
                        System.Net.HttpListenerContext context;
                        try {
                            context = await listener.GetContextAsync();
                        } catch (Exception) {
                            return; // stopped
                        }
                        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
                        context.Response.StatusCode = status;
                        context.Response.ContentType = "application/javascript";
                        context.Response.AddHeader("Access-Control-Allow-Origin", "*"); // a fetch from the page of the application, when the web view follows the redirect
                        context.Response.ContentLength64 = bytes.Length;
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        context.Response.Close();
                    }
                });
            }

            public string Url { get; }

            public void Dispose() => listener.Close();
        }
    }
}
