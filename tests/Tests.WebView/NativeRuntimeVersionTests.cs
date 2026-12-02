using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    public class NativeRuntimeVersionTests {

        [Test(Description = "The version is for the diagnostic reports: it must always be a text, also when it cannot be read")]
        public void NativeRuntimeVersion_IsNotEmpty() {
            Assert.IsNotEmpty(WebViewControl.WebView.NativeRuntimeVersion);
        }

        [Test(Description = "WKWebView has no public version: it is the one of the WebKit framework, read from its bundle")]
        [Platform("MacOsX")]
        public void NativeRuntimeVersion_OnMac_IsTheWebKitVersion() {
            StringAssert.StartsWith("WebKit ", WebViewControl.WebView.NativeRuntimeVersion);
            StringAssert.DoesNotContain("unknown", WebViewControl.WebView.NativeRuntimeVersion);
            TestContext.WriteLine(WebViewControl.WebView.NativeRuntimeVersion);
        }
    }
}
