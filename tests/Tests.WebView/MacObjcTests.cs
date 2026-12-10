using NUnit.Framework;
using WebViewControl.Native.Mac;

namespace Tests.WebView {

    // The page decides what the body of a message is: sending UTF8String to anything but a string raises an Objective-C exception
    // that cannot be caught and ends the process, so the type is checked first (MacBridgeClass.DidReceiveScriptMessage).
    [Platform("MacOsX")]
    public class MacObjcTests {

        [Test(Description = "A string is recognized as a string")]
        public void StringIsAString() {
            Assert.IsTrue(Objc.IsKindOf(Objc.NSString("hello"), "NSString"));
        }

        [Test(Description = "A number, as the body of a message posted by a page, is not a string")]
        public void NumberIsNotAString() {
            Assert.IsFalse(Objc.IsKindOf(Objc.NSNumber(true), "NSString"));
        }

        [Test(Description = "A missing object is not a string")]
        public void NothingIsNotAString() {
            Assert.IsFalse(Objc.IsKindOf(System.IntPtr.Zero, "NSString"));
        }

        [Test(Description = "A string made from native text reads back the same")]
        public void StringRoundTrips() {
            Assert.AreEqual("héllo wörld", Objc.FromNSString(Objc.NSString("héllo wörld")));
        }
    }
}
