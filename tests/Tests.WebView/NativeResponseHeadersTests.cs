using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class NativeResponseHeadersTests {

        [Test(Description = "The pages of the application schemes can read the responses")]
        public void ApplicationOriginIsAllowed() {
            var origin = "embedded" + "://app";

            var headers = NativeResponseHeaders.Build(null, 200, 0, origin);

            Assert.AreEqual(origin, headers["Access-Control-Allow-Origin"]);
            Assert.AreEqual("Origin", headers["Vary"]);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("https://example.com")]
        [TestCase("not a url")]
        public void OtherOriginsAreNotAllowed(string origin) {
            var headers = NativeResponseHeaders.Build(null, 200, 0, origin);

            Assert.IsNull(headers["Access-Control-Allow-Origin"]);
            Assert.IsFalse(NativeResponseHeaders.IsApplicationOrigin(origin));
        }

        [Test(Description = "Text is served as utf-8, a response without a type is not guessed")]
        public void ContentTypeIsComputed() {
            Assert.AreEqual("text/html; charset=utf-8", NativeResponseHeaders.GetContentType("text/html"));
            Assert.AreEqual("text/html; charset=latin1", NativeResponseHeaders.GetContentType("text/html; charset=latin1"));
            Assert.AreEqual("application/octet-stream", NativeResponseHeaders.GetContentType(null));
        }
    }
}
