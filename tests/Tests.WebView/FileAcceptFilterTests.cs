using NUnit.Framework;
using WebViewControl.Native.Mac;

namespace Tests.WebView {

    public class FileAcceptFilterTests {

        [Test(Description = "Extensions are lower cased and without the dot")]
        public void ExtensionsAreNormalized() {
            var filter = FileAcceptFilter.Parse(".PNG, .jpg ,.Tar.GZ");

            CollectionAssert.AreEqual(new[] { "png", "jpg", "tar.gz" }, filter.Extensions);
            Assert.IsEmpty(filter.MimeTypes);
            Assert.IsFalse(filter.IsEmpty);
        }

        [Test(Description = "Mime types and wildcard mime types are kept")]
        public void MimeTypesAreKept() {
            var filter = FileAcceptFilter.Parse("image/*,Application/PDF");

            CollectionAssert.AreEqual(new[] { "image/*", "application/pdf" }, filter.MimeTypes);
            Assert.IsEmpty(filter.Extensions);
        }

        [Test(Description = "Extensions and mime types can be mixed")]
        public void MixedEntries() {
            var filter = FileAcceptFilter.Parse(".txt,text/csv");

            CollectionAssert.AreEqual(new[] { "txt" }, filter.Extensions);
            CollectionAssert.AreEqual(new[] { "text/csv" }, filter.MimeTypes);
        }

        [Test(Description = "The script that is injected in the pages reports the accept attribute of the file input, from the click and from input.click()")]
        public void ScriptReportsTheAcceptOfTheInput() {
            StringAssert.Contains("'" + FileAcceptFilter.MessageType + "'", FileAcceptFilter.Script);
            StringAssert.Contains("accept: input.accept", FileAcceptFilter.Script);
            StringAssert.Contains("addEventListener('click'", FileAcceptFilter.Script);
            StringAssert.Contains("HTMLInputElement.prototype.click", FileAcceptFilter.Script);
        }

        [Test(Description = "The report of a clicked file input is read once, and only a message of that type is one")]
        public void ReadsTheReportOfTheInput() {
            Assert.IsTrue(FileAcceptFilter.TryReadMessage("{\"t\":\"fileAccept\",\"accept\":\".png,image/*\"}", out var filter));

            CollectionAssert.AreEqual(new[] { "png" }, filter.Extensions);
            CollectionAssert.AreEqual(new[] { "image/*" }, filter.MimeTypes);
        }

        [Test(Description = "A report without an accept attribute accepts everything")]
        public void ReportWithoutAcceptIsEmpty() {
            Assert.IsTrue(FileAcceptFilter.TryReadMessage("{\"t\":\"fileAccept\"}", out var filter));
            Assert.IsTrue(filter.IsEmpty);

            Assert.IsTrue(FileAcceptFilter.TryReadMessage("{\"t\":\"fileAccept\",\"accept\":5}", out filter));
            Assert.IsTrue(filter.IsEmpty);
        }

        [TestCase("{\"t\":\"call\",\"obj\":\"fileAccept\",\"method\":\"fileAccept\"}")]
        [TestCase("{\"fileAccept\":true}")]
        [TestCase("[\"fileAccept\"]")]
        [TestCase("\"fileAccept\"")]
        [TestCase("not json fileAccept")]
        [TestCase("")]
        [Test(Description = "Any other message that happens to contain the text is not the report of an input, and does not throw")]
        public void OtherMessagesAreNotReports(string json) {
            Assert.IsFalse(FileAcceptFilter.TryReadMessage(json, out var filter));
            Assert.IsNull(filter);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        [TestCase(",,")]
        [TestCase(".")]
        [TestCase("png")]
        [Test(Description = "Entries that are not an extension nor a mime type are ignored, the filter then accepts everything")]
        public void InvalidEntriesAreIgnored(string accept) {
            Assert.IsTrue(FileAcceptFilter.Parse(accept).IsEmpty);
        }
    }
}
