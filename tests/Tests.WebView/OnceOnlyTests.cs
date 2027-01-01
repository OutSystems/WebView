using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class OnceOnlyTests {

        [Test(Description = "Only the first call gets in")]
        public void OnlyTheFirstCallEnters() {
            var once = new OnceOnly();

            Assert.IsTrue(once.TryEnter());
            Assert.IsFalse(once.TryEnter());
            Assert.IsFalse(once.TryEnter());
        }

        [Test(Description = "Exactly one of many concurrent callers gets in")]
        public void OnlyOneConcurrentCallerEnters() {
            var once = new OnceOnly();

            var results = Enumerable.Range(0, 64).Select(_ => Task.Run(() => once.TryEnter())).ToArray();
            Task.WaitAll(results);

            Assert.AreEqual(1, results.Count(task => task.Result));
        }
    }
}
