using System;
using System.Diagnostics;
using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    /// <summary>
    /// The stack of a javascript error comes from the page, which is not trusted: reading it must never throw or take long, whatever the page sends.
    /// </summary>
    public class StackParsingTests {

        private static string StackTraceOf(string stack) =>
            WebViewControl.WebView.CreateJavascriptException("Error", "boom", stack, null).StackTrace;

        [Test(Description = "A frame of a V8 stack gets its function, location, line and column")]
        public void V8FrameIsRead() {
            var text = StackTraceOf("Error: boom\n    at foo (local://index.html:12:34)");

            StringAssert.Contains("at foo in local://index.html:line 12 34", text);
        }

        [Test(Description = "A frame of a JavaScriptCore stack gets its function, location, line and column")]
        public void JavascriptCoreFrameIsRead() {
            var text = StackTraceOf("foo@local://index.html:12:34");

            StringAssert.Contains("at foo in local://index.html:line 12 34", text);
        }

        [TestCase("at f (x.js:99999999999:1)")]
        [TestCase("at f (x.js:1:99999999999)")]
        [TestCase("at f (x.js:99999999999999999999999:99999999999999999999999)")]
        [TestCase("f@x.js:99999999999:1")]
        [Test(Description = "A line or a column that does not fit in an int is not an error: the frame is kept with the position 0")]
        public void PositionBeyondAnIntDoesNotThrow(string stack) {
            string text = null;

            Assert.DoesNotThrow(() => text = StackTraceOf(stack));

            StringAssert.Contains("at f in x.js:line", text);
            StringAssert.DoesNotContain("99999999999", text);
        }

        [Test(Description = "The error that is reported is the one of the script, whatever its stack")]
        public void MessageIsKeptWhateverTheStack() {
            var exception = WebViewControl.WebView.CreateJavascriptException("TypeError", "the message", "at f (x.js:99999999999:1)", null);

            Assert.AreEqual("TypeError: the message", exception.Message);
        }

        [Test(Description = "A very long line of a stack is skipped, so it cannot make the match slow")]
        public void VeryLongLineIsSkipped() {
            var stopwatch = Stopwatch.StartNew();

            Assert.DoesNotThrow(() => StackTraceOf(string.Concat(System.Linq.Enumerable.Repeat("at a ", 40000))));

            Assert.Less(stopwatch.Elapsed, TimeSpan.FromSeconds(2));
        }

        [Test(Description = "A line over the length limit gives no frame, even when it ends with one that could be read; a short line gives it")]
        public void LineOverTheLimitGivesNoFrame() {
            var frame = " at f (x.js:1:1)";

            StringAssert.DoesNotContain("at f in", StackTraceOf(new string('x', 600) + frame));
            StringAssert.Contains("at f in x.js:line 1 1", StackTraceOf(new string('x', 20) + frame));
        }

        [Test(Description = "A stack with many lines is cut, so the whole parsing stays short")]
        public void ManyLinesAreCut() {
            var line = string.Concat(System.Linq.Enumerable.Repeat("at a ", 100)); // 500 chars: not skipped, and each one is slow to fail without a limit
            var stopwatch = Stopwatch.StartNew();

            Assert.DoesNotThrow(() => StackTraceOf(string.Join("\n", System.Linq.Enumerable.Repeat(line, 20000))));

            Assert.Less(stopwatch.Elapsed, TimeSpan.FromSeconds(5));
        }

        [Test(Description = "Frames after the cut of a very long stack are not read")]
        public void FramesBeyondTheCutAreIgnored() {
            var padding = string.Join("\n", System.Linq.Enumerable.Repeat("at p (x.js:1:1)", 3000)); // more than 16 KB
            var text = StackTraceOf(padding + "\nat beyond (x.js:2:2)");

            StringAssert.Contains("at p in x.js:line 1 1", text);
            StringAssert.DoesNotContain("beyond", text);
        }

        [Test(Description = "No stack at all is fine")]
        public void MissingStackIsFine() {
            Assert.DoesNotThrow(() => StackTraceOf(null));
            Assert.DoesNotThrow(() => StackTraceOf(string.Empty));
        }
    }
}
