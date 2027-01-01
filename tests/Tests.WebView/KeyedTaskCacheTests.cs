using System;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class KeyedTaskCacheTests {

        private static KeyedTaskCache<string, int> CreateCache(Func<string, Task<int>> factory) => new KeyedTaskCache<string, int>(factory);

        [Test(Description = "The task of a key is created once and shared")]
        public void TaskOfAKeyIsCreatedOnce() {
            var created = 0;
            var cache = CreateCache(key => {
                created++;
                return Task.FromResult(created);
            });
            var owner = new object();

            var first = cache.Get("a", owner);
            var second = cache.Get("a", owner);
            var other = cache.Get("b", owner);

            Assert.AreSame(first, second);
            Assert.AreNotSame(first, other);
            Assert.AreEqual(2, created);
        }

        [Test(Description = "A task that failed is not kept: the next request creates it again")]
        public async Task FailedTaskIsReplaced() {
            var created = 0;
            var cache = CreateCache(key => ++created == 1 ? Task.FromException<int>(new InvalidOperationException("locked folder")) : Task.FromResult(7));
            var owner = new object();

            var failed = cache.Get("a", owner);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await failed);
            cache.Remove("a", failed);

            var retried = cache.Get("a", owner);
            Assert.AreNotSame(failed, retried);
            Assert.AreEqual(7, await retried);
        }

        [Test(Description = "Removing a task that is not the one kept leaves the kept one alone")]
        public void RemovingAnotherTaskKeepsTheCurrentOne() {
            var cache = CreateCache(key => Task.FromResult(1));
            var owner = new object();

            var current = cache.Get("a", owner);
            cache.Remove("a", Task.FromResult(1));

            Assert.AreSame(current, cache.Get("a", owner));
        }

        [Test(Description = "What was created for another owner (another UI thread) is not reused")]
        public void AnotherOwnerStartsFromScratch() {
            var created = 0;
            var cache = CreateCache(key => Task.FromResult(++created));

            var first = cache.Get("a", new object());
            var second = cache.Get("a", new object());

            Assert.AreNotSame(first, second);
            Assert.AreEqual(2, created);
        }

        [Test(Description = "Clearing drops everything: the next request creates the tasks again")]
        public void ClearDropsEverything() {
            var created = 0;
            var cache = CreateCache(key => Task.FromResult(++created));
            var owner = new object();

            var first = cache.Get("a", owner);
            cache.Clear();

            Assert.AreNotSame(first, cache.Get("a", owner));
        }

        [Test(Description = "A key is kept from its request until its task is removed")]
        public void KeyIsKeptUntilItsTaskIsRemoved() {
            var cache = CreateCache(key => Task.FromResult(1));
            Assert.IsFalse(cache.Contains("a"));

            var task = cache.Get("a", new object());
            Assert.IsTrue(cache.Contains("a"));

            cache.Remove("a", task);
            Assert.IsFalse(cache.Contains("a"));
        }
    }
}
