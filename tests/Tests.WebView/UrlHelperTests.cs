using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    /// <summary>
    /// What of an address is reported (messages that reach the application, logs): its origin, never the path, the query string or the fragment.
    /// </summary>
    public class UrlHelperTests {

        [TestCase("https://app.test/page?token=secret#fragment", "https://app.test")]
        [TestCase("https://user:password@app.test/page", "https://app.test")]
        [TestCase("HTTPS://APP.TEST:443/page", "https://app.test")]
        [TestCase("http://localhost:8080/index.html?x=1", "http://localhost:8080")]
        [TestCase("embedded://webview/view.html?x=1", "embedded://webview")]
        [TestCase("data:text/html,<p>secret</p>", "data:")]
        [TestCase("about:blank", "about:")]
        [TestCase("file:///users/someone/page.html", "file:")]
        [TestCase("not an address", "unknown")]
        [TestCase("", "")]
        [TestCase(null, "")]
        [Test(Description = "Only the origin of an address is reported")]
        public void OnlyTheOriginIsReported(string url, string expected) {
            Assert.AreEqual(expected, UrlHelper.GetOriginToReport(url));
        }
    }
}
