using System;
using System.IO;
using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    // The name of the assembly of an embedded resource comes from the url, so from whatever page the view shows: it must never lead out of the folder of the application
    public class AssemblyCacheTests {

        private static readonly string BaseDirectory = Path.Combine(Path.GetTempPath(), "webview-app");

        [TestCase("MyAssembly")]
        [TestCase("Company.Product.Views")]
        [TestCase("My_Assembly2")]
        [Test(Description = "A plain assembly name is looked for in the folder of the application")]
        public void PlainNameIsLookedForInTheApplicationFolder(string name) {
            Assert.IsTrue(AssemblyCache.TryGetAssemblyPath(BaseDirectory, name, null, out var path));
            Assert.AreEqual(Path.Combine(Path.GetFullPath(BaseDirectory), name + ".dll"), path);
        }

        [Test(Description = "The version goes in the name of the file")]
        public void VersionIsPartOfTheFileName() {
            Assert.IsTrue(AssemblyCache.TryGetAssemblyPath(BaseDirectory, "MyAssembly", new Version(1, 2, 3, 4), out var path));
            Assert.AreEqual(Path.Combine(Path.GetFullPath(BaseDirectory), "MyAssembly-1.2.3.4.dll"), path);
        }

        [TestCase("/tmp/asmprobe/out/Evil")]
        [TestCase("/etc/passwd")]
        [TestCase("C:\\Temp\\Evil")]
        [TestCase("C:/Temp/Evil")]
        [TestCase("\\\\server\\share\\Evil")]
        [TestCase("//server/share/Evil")]
        [TestCase("..")]
        [TestCase("../Evil")]
        [TestCase("..\\Evil")]
        [TestCase("sub/Evil")]
        [TestCase("sub\\Evil")]
        [TestCase("%2ftmp%2fEvil")]
        [TestCase("Evil;x")]
        [TestCase("Evil\0")]
        [TestCase("")]
        [TestCase(null)]
        [Test(Description = "A name that is a path (absolute, relative, a share) is refused: Path.Combine would drop the folder of the application")]
        public void NameThatIsAPathIsRefused(string name) {
            Assert.IsFalse(AssemblyCache.TryGetAssemblyPath(BaseDirectory, name, null, out var path));
            Assert.IsNull(path);
        }

        [Test(Description = "Without a folder of the application nothing is looked for")]
        public void NoApplicationFolderIsRefused() {
            Assert.IsFalse(AssemblyCache.TryGetAssemblyPath(null, "MyAssembly", null, out _));
            Assert.IsFalse(AssemblyCache.TryGetAssemblyPath("", "MyAssembly", null, out _));
        }

        [Test(Description = "A resource url that names an assembly by an absolute path does not load it, and nothing is resolved")]
        public void ResourceUrlWithAnAbsolutePathDoesNotLoadAnAssembly() {
            // a real assembly sits where the url points to: only the check of the name keeps it from being loaded
            var folder = Path.Combine(Path.GetTempPath(), "webview-evil-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try {
                File.Copy(typeof(AssemblyCache).Assembly.Location, Path.Combine(folder, "Evil.dll"));
                var cache = new AssemblyCache();

                var assembly = cache.ResolveResourceAssembly(new Uri("embedded://webview/assembly:" + folder.Replace('\\', '/') + "/Evil;x.js"), failOnMissingAssembly: false);

                Assert.IsNull(assembly);
            } finally {
                Directory.Delete(folder, true);
            }
        }
    }
}
