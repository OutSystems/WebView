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

        [TestCase("https://app.test", "https://app.test/", true)]
        [TestCase("HTTPS://APP.TEST:443/page?x=1", "https://app.test/page?x=1", true)]
        [TestCase("https://app.test/page#a", "https://app.test/page#a", true)]
        [TestCase("embedded://webview/view.html", "embedded://webview/view.html", true)]
        [TestCase("https://app.test/page", "https://app.test/other", false)]
        [TestCase("https://app.test/page?x=1", "https://app.test/page?x=2", false)]
        [TestCase("https://app.test/page", "https://app.test/page#a", false)]
        [TestCase("about:blank", "about:blank", true)]
        [TestCase("not an address", "not an address", true)]
        [TestCase("not an address", "https://app.test/", false)]
        [TestCase(null, "https://app.test/", false)]
        [TestCase(null, null, false)]
        [Test(Description = "A navigation is recognized in the canonical address the web view reports for it")]
        public void TheSameAddressIsRecognizedInItsCanonicalForm(string url, string otherUrl, bool expected) {
            Assert.AreEqual(expected, UrlHelper.IsSameAddress(url, otherUrl));
            Assert.AreEqual(expected, UrlHelper.IsSameAddress(otherUrl, url));
        }
    }
}
