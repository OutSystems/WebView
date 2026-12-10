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

        [Test(Description = "A redirect to an http url that fails is a failed resource: what the server answered is not used")]
        public async Task RequestRedirectToHttpThatFails() {
            using var server = new LocalHttpServer(500, "window.errorPageRan = true;");
            await Run(async () => {
                TargetView.BeforeResourceLoad += (resourceHandler) => {
                    if (new Uri(resourceHandler.Url).AbsolutePath.TrimStart('/') == ResourceJs) {
                        resourceHandler.Redirect(server.Url);
                    }
                };
                await Load(HtmlWithResource);

                Assert.IsTrue(await TargetView.EvaluateScript<bool>("return window.scriptFailed === true"), "the script did not fail");
                Assert.IsFalse(await TargetView.EvaluateScript<bool>("return window.errorPageRan === true"), "the content of the error was run");
            });
        }

        // answers every request with the same status and javascript, on a free port of localhost
        private sealed class LocalHttpServer : IDisposable {

            private readonly System.Net.HttpListener listener = new System.Net.HttpListener();

            public LocalHttpServer(int status, string script) {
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
                        var content = System.Text.Encoding.UTF8.GetBytes(script);
                        context.Response.StatusCode = status;
                        context.Response.ContentType = "application/javascript";
                        context.Response.ContentLength64 = content.Length;
                        context.Response.OutputStream.Write(content, 0, content.Length);
                        context.Response.Close();
                    }
                });
            }

            public string Url { get; }

            public void Dispose() => listener.Close();
        }
    }
}
