using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tests.WebView {

    /// <summary>
    /// IsSecurityDisabled never turns the same origin policy of the browser off: a frame of another origin must not reach the top window (and
    /// its bridge, which only sees that a message comes from the main frame), and the requests of a script still need the CORS header.
    /// </summary>
    public class WebSecurityTests : WebViewTestBase {

        // the property has to be set before the browser is created
        protected override WebViewControl.WebView CreateView() => new WebViewControl.WebView { IsSecurityDisabled = true };

        [Test(Description = "A frame of another origin cannot reach the top window, also when IsSecurityDisabled is set")]
        public async Task FrameOfAnotherOriginCannotReachTheTopWindow() {
            // reports what the frame can do with the top window: read its document, and see its bridge
            var frame = "<html><body><script>" +
                "var outcome = 'blocked';" +
                "try { if (window.top.document.body) { outcome = 'reached-document'; } } catch (e) { }" +
                "try { if (window.top.__rv) { outcome = 'reached-bridge'; } } catch (e) { }" +
                "new Image().src = '/result/' + outcome;" +
                "</script></body></html>";

            await Run(async () => {
                using var server = new ReportingServer(frame);
                await Load($"<html><body><iframe src='{server.Url}frame'></iframe></body></html>");
                Assert.AreEqual("blocked", await server.WaitForResult("the frame did not report (it was not loaded)"));
            });
        }

        [Test(Description = "A script cannot read a response of another origin that has no CORS header, also when IsSecurityDisabled is set")]
        public async Task CrossOriginFetchStillNeedsTheCorsHeader() {
            await Run(async () => {
                using var server = new ReportingServer("data");
                await Load($"<html><body><script>fetch('{server.Url}data').then(function () {{ new Image().src = '{server.Url}result/fetch-ok'; }}, " +
                           $"function () {{ new Image().src = '{server.Url}result/fetch-blocked'; }});</script></body></html>");
                Assert.AreEqual("fetch-blocked", await server.WaitForResult("the page did not report"));
            });
        }

        /// <summary>
        /// A local server (another origin than the pages of the tests): it answers <c>/result/x</c> by recording x, and anything else with the body, without CORS headers.
        /// </summary>
        private sealed class ReportingServer : IDisposable {

            private readonly HttpListener listener = new HttpListener();
            private readonly TaskCompletionSource<string> result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task serving;

            public string Url { get; }

            public ReportingServer(string body) {
                var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                tcp.Stop();

                Url = $"http://127.0.0.1:{port}/";
                listener.Prefixes.Add(Url);
                listener.Start();
                serving = Task.Run(async () => {
                    while (listener.IsListening) {
                        HttpListenerContext context;
                        try {
                            context = await listener.GetContextAsync();
                        } catch (Exception) {
                            return; // stopped
                        }
                        var path = context.Request.Url.AbsolutePath;
                        var content = Array.Empty<byte>();
                        if (path.StartsWith("/result/")) {
                            result.TrySetResult(path.Substring("/result/".Length));
                        } else {
                            context.Response.ContentType = "text/html";
                            content = Encoding.UTF8.GetBytes(body);
                        }
                        context.Response.OutputStream.Write(content, 0, content.Length);
                        context.Response.Close();
                    }
                });
            }

            public async Task<string> WaitForResult(string failureMessage) {
                var done = await Task.WhenAny(result.Task, Task.Delay(15000));
                Assert.AreSame(result.Task, done, failureMessage);
                return result.Task.Result;
            }

            public void Dispose() {
                listener.Close();
                serving.Wait(5000);
            }
        }
    }
}
