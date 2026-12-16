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
        [TestCase("about:blank", "about:blank", true)]
        [TestCase("about:blank", "about:srcdoc", false)]
        [TestCase("data:text/html,<p>a</p>", "data:text/html,<p>a</p>", true)]
        [TestCase("data:text/html,<p>a</p>", "data:text/html,<p>b</p>", false)]
        [TestCase("file:///a/index.html", "file:///b/index.html", false)]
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

        [TestCase("{\"t\":\"call\"}", true)]
        [TestCase("  {\"t\":\"ctx\"}", true)]
        [TestCase("hello", false)]
        [TestCase("1", false)]
        [TestCase("[]", false)]
        [TestCase("null", false)]
        [TestCase("\"text\"", false)]
        [TestCase("{\"t\":", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        [Test(Description = "A message of the page that is not a JSON object is refused instead of throwing: the page can post anything")]
        public void OnlyJsonObjectsAreMessages(string json, bool expected) {
            var parsed = BridgeMessageFilter.TryParseMessage(json, out var document);
            using (document) {
                Assert.AreEqual(expected, parsed);
                Assert.AreEqual(expected, document != null);
            }
        }

        [Test(Description = "The fields of a message are read only when they have the expected type")]
        public void FieldsAreReadOnlyWithTheExpectedType() {
            using (var document = JsonDocument.Parse("{\"s\":\"text\",\"n\":5,\"f\":1.5,\"b\":true,\"x\":null}")) {
                var message = document.RootElement;

                Assert.IsTrue(BridgeMessageFilter.TryGetString(message, "s", out var text));
                Assert.AreEqual("text", text);
                Assert.IsFalse(BridgeMessageFilter.TryGetString(message, "n", out _));
                Assert.IsFalse(BridgeMessageFilter.TryGetString(message, "x", out _));
                Assert.IsFalse(BridgeMessageFilter.TryGetString(message, "missing", out _));

                Assert.IsTrue(BridgeMessageFilter.TryGetInt32(message, "n", out var number));
                Assert.AreEqual(5, number);
                Assert.IsFalse(BridgeMessageFilter.TryGetInt32(message, "f", out _));
                Assert.IsFalse(BridgeMessageFilter.TryGetInt32(message, "s", out _));
                Assert.IsFalse(BridgeMessageFilter.TryGetInt32(message, "missing", out _));

                Assert.IsTrue(BridgeMessageFilter.TryGetBoolean(message, "b", out var flag));
                Assert.IsTrue(flag);
                Assert.IsFalse(BridgeMessageFilter.TryGetBoolean(message, "n", out _));
                Assert.IsFalse(BridgeMessageFilter.TryGetBoolean(message, "missing", out _));
            }
        }

        private const string Call = "{\"t\":\"call\",\"id\":1}";
        private const string FileDrag = "{\"t\":\"filedrag\",\"count\":2}";

        [TestCase(Call, "https://app.test/other", true)]
        [TestCase(Call, "https://evil.test/page", false)]
        [TestCase(Call, "embedded://webview/view.html", false)]
        [TestCase(FileDrag, "https://app.test/other", true)]
        [TestCase(FileDrag, "embedded://webview/view.html", true)]
        [TestCase(FileDrag, "https://evil.test/page", false)]
        [TestCase("not json", "https://evil.test/page", false)]
        [TestCase("not json", "https://app.test/page", true)]
        [Test(Description = "Only the documents of the origin of the top document are bridged, the other frames can only report the drag of files, if they are trusted")]
        public void MessagesAreBridgedOnlyFromTrustedFrames(string message, string source, bool expected) {
            Assert.AreEqual(expected, BridgeMessageFilter.ShouldBridge(message, source, "https://app.test/page", ApplicationSchemes));
        }

        [TestCase(Call, "about:blank", false)]
        [TestCase(Call, "about:srcdoc", false)]
        [TestCase(Call, "data:text/html,<p>frame</p>", false)]
        [TestCase(Call, "https://evil.test/page", false)]
        [TestCase(FileDrag, "data:text/html,<p>frame</p>", false)]
        [Test(Description = "A document without an origin of its own (about:blank, data:) is never bridged, not even when its address is the one of the top document: a frame of a third party page can have the very same address")]
        public void FramesInADocumentWithoutAHostAreNotBridged(string message, string source, bool expected) {
            Assert.AreEqual(expected, BridgeMessageFilter.ShouldBridge(message, source, "about:blank", ApplicationSchemes));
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
