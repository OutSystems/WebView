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
            Assert.IsFalse(handler.Handled);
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
