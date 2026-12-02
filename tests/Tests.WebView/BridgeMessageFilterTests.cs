using System.Text.Json;
using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class BridgeMessageFilterTests {

        private static readonly string[] ApplicationSchemes = { "embedded", "custom", "local" };

        [TestCase("https://app.test/page", "https://app.test/other", true)]
        [TestCase("HTTPS://APP.TEST:443/page", "https://app.test/other", true)]
        [TestCase("https://app.test/page", "http://app.test/page", false)]
        [TestCase("https://evil.test/page", "https://app.test/page", false)]
        [TestCase("https://app.test:8443/page", "https://app.test/page", false)]
        [TestCase("embedded://webview/a.html", "embedded://webview/b.html", true)]
        [TestCase("", "", true)]
        [TestCase(null, "https://app.test/", false)]
        [TestCase("https://app.test/", null, false)]
        [Test(Description = "Two addresses are the same origin when scheme, host and port match")]
        public void SameOrigin(string source, string reference, bool expected) {
            Assert.AreEqual(expected, BridgeMessageFilter.IsSameOrigin(source, reference));
        }

        [TestCase("https://evil.test/page", false)]
        [TestCase("https://app.test/other", true)]
        [TestCase("embedded://webview/view.html", true)]
        [TestCase("CUSTOM://x/y", true)]
        [TestCase("local://index.html", true)]
        [TestCase("not an address", false)]
        [TestCase(null, false)]
        [Test(Description = "Only the frames served by the application, or of the origin of the top document, are trusted")]
        public void TrustedFrame(string source, bool expected) {
            Assert.AreEqual(expected, BridgeMessageFilter.IsTrustedFrame(source, "https://app.test/page", ApplicationSchemes));
        }

        [TestCase("{\"t\":\"filedrag\",\"count\":2}", true)]
        [TestCase("{\"t\":\"call\",\"obj\":\"filedrag\"}", false)]
        [TestCase("{\"t\":1}", false)]
        [TestCase("[\"filedrag\"]", false)]
        [TestCase("not json", false)]
        [TestCase("", false)]
        [Test(Description = "Only the message of type filedrag is the one that reports a drag of files")]
        public void FileDragMessage(string message, bool expected) {
            Assert.AreEqual(expected, BridgeMessageFilter.IsFileDragMessage(message));
        }

        [TestCase("{\"count\":3}", true, 3)]
        [TestCase("{\"count\":1}", true, 1)]
        [TestCase("{\"count\":10000}", true, 10000)]
        [TestCase("{\"count\":10001}", true, 10000)]
        [TestCase("{\"count\":2147483647}", true, 10000)]
        [TestCase("{\"count\":0}", false, 0)]
        [TestCase("{\"count\":-5}", false, 0)]
        [TestCase("{\"count\":1.5}", false, 0)]
        [TestCase("{\"count\":99999999999}", false, 0)]
        [TestCase("{\"count\":\"3\"}", false, 0)]
        [TestCase("{}", false, 0)]
        [TestCase("[1]", false, 0)]
        [Test(Description = "The number of dragged files is decided by the page: only a plausible one is accepted, and it is limited")]
        public void DraggedFileCount(string json, bool expectedValid, int expectedCount) {
            using (var document = JsonDocument.Parse(json)) {
                var valid = BridgeMessageFilter.TryGetDraggedFileCount(document.RootElement, out var count);

                Assert.AreEqual(expectedValid, valid);
                Assert.AreEqual(expectedCount, count);
            }
        }
    }
}
