using NUnit.Framework;
using WebViewControl;
using WebViewControl.Native.Mac;

namespace Tests.WebView {

    public class MacResourceTypeTests {

        [TestCase("style", ResourceType.Stylesheet)]
        [TestCase("script", ResourceType.Script)]
        [TestCase("image", ResourceType.Image)]
        [TestCase("font", ResourceType.FontResource)]
        [TestCase("empty", ResourceType.Xhr)]
        [TestCase("SCRIPT", ResourceType.Script)]
        [TestCase("serviceworker", ResourceType.ServiceWorker)]
        [TestCase("document", ResourceType.Unknown)]
        [TestCase("", ResourceType.Unknown)]
        [TestCase(null, ResourceType.Unknown)]
        [Test(Description = "The resource type is taken from the fetch metadata of the request, and is unknown without it")]
        public void TypeFromFetchDestination(string destination, ResourceType expected) {
            Assert.AreEqual(expected, MacResourceRequest.ToResourceType(destination));
        }
    }
}
