using System;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl;
using WebViewControl.Native;

namespace Tests.WebView {

    public class CorsResourceFetcherTests {

        [TestCase("https://cdn.example.com/a.css", "GET", ResourceType.Stylesheet, true)]
        [TestCase("http://cdn.example.com/a.woff", "get", ResourceType.FontResource, true)]
        [TestCase("https://cdn.example.com/a.woff", null, ResourceType.FontResource, true)]
        [TestCase("https://cdn.example.com/a.js", "GET", ResourceType.Script, false)]
        [TestCase("https://cdn.example.com/a.png", "GET", ResourceType.Image, false)]
        [TestCase("https://cdn.example.com/api", "GET", ResourceType.Xhr, false)]
        [TestCase("https://cdn.example.com/a.css", "POST", ResourceType.Stylesheet, false)]
        [TestCase("embedded://webview/a.css", "GET", ResourceType.Stylesheet, false)]
        [TestCase("not a url", "GET", ResourceType.Stylesheet, false)]
        [TestCase(null, "GET", ResourceType.Stylesheet, false)]
        public void OnlyStylesheetsAndFontsFromTheWebAreFetched(string url, string method, ResourceType type, bool expected) {
            Assert.AreEqual(expected, CorsResourceFetcher.ShouldFetch(url, method, type));
        }

        [TestCase(200, true)]
        [TestCase(204, true)]
        [TestCase(304, false)]
        [TestCase(404, false)]
        [TestCase(407, false)]
        [TestCase(500, false)]
        [Test(Description = "Only a success is served: a proxy that asks for credentials or an error page is left to the browser")]
        public void OnlyASuccessIsServed(int status, bool expected) {
            Assert.AreEqual(expected, CorsResourceFetcher.ShouldServe(new ResourceResponse { StatusCode = status }));
        }

        [Test]
        public void NoAnswerIsNotServed() {
            Assert.IsFalse(CorsResourceFetcher.ShouldServe(null));
        }

        [Test]
        public async Task FetchesTheResourceAndAddsTheCorsHeader() {
            var port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            string receivedAccept = null, receivedHost = null;
            var serving = Task.Run(async () => {
                var context = await listener.GetContextAsync();
                receivedAccept = context.Request.Headers["Accept"];
                receivedHost = context.Request.Headers["Host"];
                context.Response.ContentType = "text/css";
                context.Response.Headers["Access-Control-Allow-Origin"] = "http://other";
                context.Response.Headers["X-Custom"] = "1";
                context.Response.Headers["Content-Encoding"] = "gzip";
                using (var gzip = new GZipStream(context.Response.OutputStream, CompressionMode.Compress)) {
                    var bytes = System.Text.Encoding.UTF8.GetBytes("body{color:red}");
                    gzip.Write(bytes, 0, bytes.Length);
                }
                context.Response.Close();
            });

            var request = new NameValueCollection { { "Accept", "text/css" }, { "Host", "ignored.example" } };
            var response = await CorsResourceFetcher.FetchAsync($"http://127.0.0.1:{port}/a.css", request, false);
            await serving;

            Assert.AreEqual(200, response.StatusCode);
            Assert.AreEqual("text/css", response.MimeType);
            Assert.AreEqual("body{color:red}", System.Text.Encoding.UTF8.GetString(response.ReadContent()));
            Assert.AreEqual("*", response.Headers["Access-Control-Allow-Origin"]);
            Assert.AreEqual("1", response.Headers["X-Custom"]);
            Assert.IsNull(response.Headers["Content-Encoding"]);
            Assert.AreEqual("text/css", receivedAccept);
            Assert.AreNotEqual("ignored.example", receivedHost);
        }

        [Test]
        public async Task KeepsTheStatusOfAnErrorResponse() {
            var port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            var serving = Task.Run(async () => {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = 404;
                context.Response.Close();
            });

            var response = await CorsResourceFetcher.FetchAsync($"http://127.0.0.1:{port}/missing.css", null, false);
            await serving;

            Assert.AreEqual(404, response.StatusCode);
            Assert.AreEqual("*", response.Headers["Access-Control-Allow-Origin"]);
        }

        [Test]
        public void ARefusedConnectionFails() {
            Assert.CatchAsync(async () => await CorsResourceFetcher.FetchAsync($"http://127.0.0.1:{GetFreePort()}/a.css", null, false));
        }

        private static int GetFreePort() {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
