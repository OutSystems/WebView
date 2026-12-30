using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tests.WebView {

    // What the web view enforces in the pages through the script of the bridge (the settings of the frames)
    public class PageSettingsTests : WebViewTestBase {

        private const string Page = "<html><body><input id='file' type='file'><p>page</p></body></html>";

        private Task<bool> Prevented(string eventScript) =>
            TargetView.EvaluateScript<bool>(eventScript);

        [TestCase(true, true)]
        [TestCase(false, false)]
        [Test(Description = "The context menu of the page is suppressed only when the built-in menus are disabled")]
        public async Task ContextMenuFollowsTheSetting(bool disabled, bool expectedPrevented) {
            await Run(async () => {
                TargetView.DisableBuiltinContextMenus = disabled;
                await Load(Page);

                Assert.AreEqual(expectedPrevented, await Prevented(
                    "var e = new MouseEvent('contextmenu', { bubbles: true, cancelable: true }); document.body.dispatchEvent(e); return e.defaultPrevented;"));
            });
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [Test(Description = "The keys reach the page only when the keyboard input is not disabled")]
        public async Task KeyboardFollowsTheSetting(bool disabled, bool expectedReceived) {
            await Run(async () => {
                TargetView.IsKeyboardInputDisabled = disabled;
                await Load(Page);

                Assert.AreEqual(expectedReceived, await Prevented(
                    "window.keyReceived = false; document.addEventListener('keydown', function () { window.keyReceived = true; });" +
                    "document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'a', bubbles: true, cancelable: true })); return window.keyReceived;"));
            });
        }

        [Test(Description = "The file chooser of an input is not opened when the file dialogs are disabled")]
        public async Task FileDialogsAreSuppressed() {
            await Run(async () => {
                TargetView.DisableFileDialogs = true;
                await Load(Page);

                Assert.IsTrue(await Prevented(
                    "var e = new MouseEvent('click', { bubbles: true, cancelable: true }); document.getElementById('file').dispatchEvent(e); return e.defaultPrevented;"));
            });
        }

        [Test(Description = "An uncaught error of a frame is reported with the name of the frame, the one of the page with an empty name")]
        public async Task UncaughtErrorsOfFramesAreReportedWithTheFrameName() {
            var reported = new TaskCompletionSource<(string message, string frame)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = new System.Collections.Concurrent.ConcurrentBag<(string message, string frame)>();

            await WithUnhandledExceptionHandling(async () => {
                TargetView.UnhandledAsyncException += OnError;
                void OnError(WebViewControl.UnhandledAsyncExceptionEventArgs e) {
                    all.Add((e.Exception.Message, e.FrameName));
                    if (e.FrameName == "child") { // (the browser may hide the details of the error of a frame: "Script error.")
                        reported.TrySetResult((e.Exception.Message, e.FrameName));
                    }
                }

                await Load("<html><body><iframe name='child' srcdoc=\"<script>setTimeout(function () { throw new Error('from the frame'); }, 0);</script>\"></iframe>" +
                           "<script>setTimeout(function () { throw new Error('from the page'); }, 0);</script></body></html>");

                for (var i = 0; i < 100 && !(all.Any(e => e.frame == "child") && all.Any(e => e.message.Contains("from the page"))); i++) {
                    await Task.Delay(100);
                }
                TargetView.UnhandledAsyncException -= OnError;
                Assert.IsTrue(reported.Task.IsCompleted, "the error of the frame was not reported");
                Assert.AreEqual("child", reported.Task.Result.frame);
                Assert.IsTrue(all.Any(e => e.message.Contains("from the page") && e.frame == string.Empty), "the error of the page is reported without a frame name");
            }, exception => true);
        }

        [Test(Description = "The state of the page is readable from a thread that is not the UI thread, without waiting for it")]
        public async Task PageStateIsReadableFromAnotherThread() {
            await Run(async () => {
                await Load("<html><head><title>read me</title></head><body></body></html>");

                var (title, canGoBack, canGoForward) = await Task.Run(() => (TargetView.Title, TargetView.CanGoBack, TargetView.CanGoForward));

                Assert.AreEqual("read me", title);
                Assert.IsFalse(canGoBack);
                Assert.IsFalse(canGoForward);
            });
        }

        [Test(Description = "A page restored from the back/forward cache gets its calls rejected (what it had in flight is lost) and can script and call again")]
        public async Task PageRestoredFromTheCacheCanCallAgain() {
            await Run(async () => {
                var never = new TaskCompletionSource<int>();
                RegisterJavascriptObject("Pending", (Func<Task<int>>)(() => never.Task));
                RegisterJavascriptObject("Quick", (Func<int>)(() => 7));
                await Load("<html><body></body></html>");

                TargetView.ExecuteScript("window.outcome = 'waiting'; Pending.invoke().then(function () { window.outcome = 'resolved'; }, function () { window.outcome = 'rejected'; });");
                var contextCreatedAgain = new TaskCompletionSource<bool>();
                TargetView.JavascriptContextCreated += _ => contextCreatedAgain.TrySetResult(true);
                TargetView.ExecuteScript("window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));");
                await contextCreatedAgain.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var deadline = DateTime.UtcNow.AddSeconds(10);
                string outcome;
                do {
                    outcome = await TargetView.EvaluateScript<string>("return window.outcome;");
                    await Task.Delay(50);
                } while (outcome == "waiting" && DateTime.UtcNow < deadline);

                Assert.AreEqual("rejected", outcome);
                Assert.AreEqual(7, await TargetView.EvaluateScript<int>("return Quick.invoke();"));
            });
        }

        [Test(Description = "A page whose content security policy (in a meta tag, that is in force after the bridge looked) forbids eval can still be scripted")]
        public async Task ScriptsRunInAPageThatForbidsEval() {
            await Run(async () => {
                await Load("<html><head><meta http-equiv='Content-Security-Policy' content=\"script-src 'unsafe-inline'\"></head><body>no eval</body></html>");

                Assert.AreEqual(2, await TargetView.EvaluateScript<int>("return 1 + 1;"));
                Assert.AreEqual("no eval", await TargetView.EvaluateScript<string>("return document.body.textContent;"));
                Assert.AreEqual(3, await TargetView.EvaluateScript<int>("return 1 + 2;"));
            });
        }
    }
}
