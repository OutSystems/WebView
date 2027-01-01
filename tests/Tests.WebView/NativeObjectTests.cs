using System.Linq;
using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class NativeObjectTests {

        public class Target {
            public int Sum(int a, int b) => a + b;
            public string Echo(string text) => text;
        }

        [Test(Description = "Only the methods of the registered object are callable from the page, not the ones every object has")]
        public void MethodsInheritedFromObjectAreNotExposed() {
            var nativeObject = new NativeObject("target", new Target(), null);

            CollectionAssert.AreEquivalent(new[] { "sum", "echo" }, nativeObject.MethodNames.ToArray());
            Assert.IsFalse(nativeObject.TryGetMethod("toString", out _));
            Assert.IsFalse(nativeObject.TryGetMethod("getType", out _));
            Assert.IsFalse(nativeObject.TryGetMethod("equals", out _));
            Assert.IsFalse(nativeObject.TryGetMethod("getHashCode", out _));
        }

        [Test(Description = "The names are the ones of the methods with the first letter in lower case")]
        public void MethodNamesStartInLowerCase() {
            var nativeObject = new NativeObject("target", new Target(), null);

            Assert.IsTrue(nativeObject.TryGetMethod("sum", out _));
            Assert.IsFalse(nativeObject.TryGetMethod("Sum", out _));
            Assert.IsFalse(nativeObject.TryGetMethod(null, out _));
        }

        [Test(Description = "The arguments sent by the page are converted to the parameters and the method runs with them")]
        public void ArgumentsAreConvertedAndInvoked() {
            var target = new Target();
            var nativeObject = new NativeObject("target", target, null);
            nativeObject.TryGetMethod("sum", out var method);

            var result = method.Invoke(target, method.ConvertArguments("[2, 3]"));

            Assert.AreEqual(5, result);
        }

        [Test(Description = "A call with fewer arguments than the method needs is refused with a message")]
        public void MissingArgumentsAreRefused() {
            var nativeObject = new NativeObject("target", new Target(), null);
            nativeObject.TryGetMethod("sum", out var method);

            var exception = Assert.Throws<System.ArgumentException>(() => method.ConvertArguments("[2]"));

            StringAssert.Contains("Sum", exception.Message);
        }
    }
}
