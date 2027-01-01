using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    public class ResourceHandlerTests {

        private static ResourceHandler CreateHandler(Action<Exception> errorHandler = null) =>
            new ResourceHandler("GET", "embedded://webview/test.js", null, null, errorHandler);

        [Test(Description = "A handler that was not given a response is not handled")]
        public void NotHandledByDefault() {
            Assert.IsFalse(CreateHandler().Handled);
        }

        [Test(Description = "Responding with a stream or text handles the request")]
        public void RespondingHandlesTheRequest() {
            var handler = CreateHandler();
            handler.RespondWith(new MemoryStream(), "js");
            Assert.IsTrue(handler.Handled);

            handler = CreateHandler();
            handler.RespondWithText("hello");
            Assert.IsTrue(handler.Handled);
        }

        [Test(Description = "A response with a stream has the mime type of its extension, and the stream is left to its owner")]
        public void StreamResponseHasTheMimeTypeOfTheExtension() {
            var handler = CreateHandler();
            var stream = new MemoryStream();

            handler.RespondWith(stream, "js");

            Assert.AreSame(stream, handler.Response);
            Assert.AreEqual(ResourcesManager.GetExtensionMimeType("js"), handler.MimeType);
            Assert.IsFalse(handler.AutoDisposeStream);
        }

        [Test(Description = "A text response has the mime type of the requested url and is not disposed by the handler")]
        public void TextResponseHasTheMimeTypeOfTheUrl() {
            var handler = CreateHandler();

            handler.RespondWithText("hello");

            Assert.AreEqual(ResourcesManager.GetExtensionMimeType("js"), handler.MimeType);
            Assert.IsFalse(handler.AutoDisposeStream);
        }

        [TestCase("embedded://webview/index", "text/html", Description = "A document has no extension")]
        [TestCase("embedded://webview/page.html?x=1.js", "text/html", Description = "The query is not the extension")]
        [TestCase("embedded://webview/style.css", "text/css")]
        [TestCase("embedded://webview/data.unknownext", "text/plain", Description = "Never served as a download")]
        public void TextResponseMimeTypeIsInferredFromTheUrl(string url, string expected) {
            var handler = new ResourceHandler("GET", url, null, null, null);

            handler.RespondWithText("hello");

            Assert.AreEqual(expected, handler.MimeType);
        }

        [Test(Description = "A response with a file has the mime type of the file and the stream is disposed by the handler")]
        public void FileResponseHasTheMimeTypeOfTheFile() {
            var file = Path.Combine(Path.GetTempPath(), "webview-test-" + Guid.NewGuid().ToString("N") + ".css");
            File.WriteAllText(file, "body {}");
            var handler = CreateHandler();
            try {
                handler.RespondWith(file);

                Assert.IsTrue(handler.Handled);
                Assert.AreEqual(ResourcesManager.GetMimeType(file), handler.MimeType);
                Assert.IsTrue(handler.AutoDisposeStream);
            } finally {
                handler.Response?.Dispose();
                File.Delete(file);
            }
        }

        [Test(Description = "A redirect keeps the address it was given")]
        public void RedirectKeepsTheAddress() {
            var handler = CreateHandler();

            handler.Redirect("embedded://webview/other.js");

            Assert.AreEqual("embedded://webview/other.js", handler.RedirectUrl);
        }

        [Test(Description = "An exception in an async response is ignored when there is no error handler, and the request still completes")]
        public async Task AsyncResponseErrorWithoutHandlerCompletes() {
            var handler = CreateHandler();

            handler.BeginAsyncResponse(() => throw new InvalidOperationException("failed"));

            await handler.WaitForAsyncResponsesAsync();
            Assert.IsFalse(handler.Handled);
        }

        [Test(Description = "Redirecting handles the request")]
        public void RedirectHandlesTheRequest() {
            var handler = CreateHandler();
            handler.Redirect("embedded://webview/other.js");
            Assert.IsTrue(handler.Handled);
        }

        [Test(Description = "Text responses are utf-8 with a byte order mark")]
        public void TextIsUtf8WithPreamble() {
            var handler = CreateHandler();
            handler.RespondWithText("é");

            using (var reader = new MemoryStream()) {
                handler.Response.CopyTo(reader);
                var expected = Encoding.UTF8.GetPreamble();
                CollectionAssert.AreEqual(expected, reader.ToArray().AsSpan(0, expected.Length).ToArray());
                Assert.AreEqual("é", Encoding.UTF8.GetString(reader.ToArray(), expected.Length, reader.ToArray().Length - expected.Length));
            }
        }

        [Test(Description = "An exception in an async response is reported and does not leave the request waiting")]
        public async Task AsyncResponseErrorIsReportedAndCompletes() {
            Exception reported = null;
            var handler = CreateHandler(e => reported = e);

            handler.BeginAsyncResponse(() => throw new InvalidOperationException("failed"));
            await handler.WaitForAsyncResponsesAsync();

            Assert.IsInstanceOf<InvalidOperationException>(reported);
            Assert.AreEqual("failed", reported.Message);
        }

        [Test(Description = "Async responses started by other async responses are waited for")]
        public async Task NestedAsyncResponsesAreAwaited() {
            var handler = CreateHandler();

            handler.BeginAsyncResponse(() => {
                handler.BeginAsyncResponse(() => {
                    System.Threading.Thread.Sleep(50);
                    handler.RespondWithText("done");
                });
            });
            await handler.WaitForAsyncResponsesAsync();

            Assert.IsTrue(handler.Handled);
        }
    }
}
