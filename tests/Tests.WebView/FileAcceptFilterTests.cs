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
