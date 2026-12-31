using System;
using System.Collections.Concurrent;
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

        [TestCase(true, true)]
        [TestCase(false, false)]
        [Test(Description = "The file chooser of an input is not opened only when the file dialogs are disabled")]
        public async Task FileDialogsFollowTheSetting(bool disabled, bool expectedPrevented) {
            await Run(async () => {
                TargetView.DisableFileDialogs = disabled;
                await Load(Page);

                Assert.AreEqual(expectedPrevented, await Prevented(
                    "var e = new MouseEvent('click', { bubbles: true, cancelable: true }); document.getElementById('file').dispatchEvent(e); return e.defaultPrevented;"));
            });
        }

        [Test(Description = "The file choosers that a script opens are refused when the file dialogs are disabled")]
        public async Task FilePickersAreRefusedWhenFileDialogsAreDisabled() {
            await Run(async () => {
                TargetView.DisableFileDialogs = true;
                await Load(Page);

                if (OperatingSystem.IsWindows()) {
                    // without a user gesture Chromium refuses showPicker (NotAllowedError): refused by the bridge, it returns without opening anything.
                    // (WebKit ignores it without a user gesture, and does not tell: the call cannot show whether the bridge refused it there)
                    Assert.AreEqual("refused", await TargetView.EvaluateScript<string>(
                        "try { document.getElementById('file').showPicker(); return 'refused'; } catch (e) { return e.name; }"));
                }
                // (WebKit has no showOpenFilePicker)
                var openFilePicker = await TargetView.EvaluateScript<string>(
                    "if (typeof window.showOpenFilePicker !== 'function') { return 'absent'; }" +
                    "return window.showOpenFilePicker().then(function () { return 'opened'; }, function (e) { return e.name + ': ' + e.message; });");
                Assert.AreEqual(OperatingSystem.IsWindows() ? "AbortError: File dialogs are disabled" : "absent", openFilePicker);
            });
        }

        // the scripts below run in the frame: w is its window, doc its document. Each returns true when what it does was blocked
        private const string ContextMenuBlocked = "var e = new w.MouseEvent('contextmenu', { bubbles: true, cancelable: true }); doc.body.dispatchEvent(e); return e.defaultPrevented;";
        private const string KeyBlocked = "var received = false; doc.addEventListener('keydown', function () { received = true; });" +
                                          "doc.body.dispatchEvent(new w.KeyboardEvent('keydown', { key: 'a', bubbles: true, cancelable: true })); return !received;";
        private const string FileChooserBlocked = "var e = new w.MouseEvent('click', { bubbles: true, cancelable: true }); doc.getElementById('file').dispatchEvent(e); return e.defaultPrevented;";

        private const string FrameContent = "<input id=&quot;file&quot; type=&quot;file&quot;><input id=&quot;text&quot;><p>frame</p>";

        private Task<bool> InFrame(string frameId, string script) =>
            TargetView.EvaluateScript<bool>($"var frame = document.getElementById('{frameId}'); var w = frame && frame.contentWindow; var doc = w && w.document;" +
                                            "if (!doc || doc.readyState !== 'complete' || !doc.body) { return false; } " + script);

        // the settings reach a frame through postMessage: what is blocked is blocked after a while
        private async Task<bool> BlockedInFrame(string frameId, string script) {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            bool blocked;
            while (!(blocked = await InFrame(frameId, script)) && DateTime.UtcNow < deadline) {
                await Task.Delay(50);
            }
            return blocked;
        }

        private void DisableAll() {
            TargetView.DisableBuiltinContextMenus = true;
            TargetView.IsKeyboardInputDisabled = true;
            TargetView.DisableFileDialogs = true;
        }

        [TestCase(false)]
        [TestCase(true)]
        [Test(Description = "The settings of the frames apply in a frame, also in one added after they were set")]
        public async Task SettingsApplyInFrames(bool frameAddedLater) {
            await Run(async () => {
                DisableAll();
                if (frameAddedLater) {
                    await Load(Page);
                    await TargetView.EvaluateScript<bool>($"var f = document.createElement('iframe'); f.id = 'f'; f.srcdoc = \"{FrameContent.Replace("&quot;", "'")}\"; document.body.appendChild(f); return true;");
                } else {
                    await Load($"<html><body><iframe id='f' srcdoc=\"{FrameContent}\"></iframe></body></html>");
                }

                Assert.IsTrue(await BlockedInFrame("f", ContextMenuBlocked), "context menu");
                Assert.IsTrue(await BlockedInFrame("f", KeyBlocked), "keyboard");
                Assert.IsTrue(await BlockedInFrame("f", FileChooserBlocked), "file chooser");
            });
        }

        [Test(Description = "The settings of the frames changed while a page is shown apply in it and in its frames, and are lifted when they are set back")]
        public async Task SettingsChangedWhileThePageIsShownApplyInItsFrames() {
            await Run(async () => {
                await Load($"<html><body><iframe id='f' srcdoc=\"{FrameContent}\"></iframe></body></html>");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!await InFrame("f", "return true;") && DateTime.UtcNow < deadline) {
                    await Task.Delay(50);
                }
                Assert.IsFalse(await InFrame("f", KeyBlocked), "the keyboard should not be disabled yet");

                DisableAll();
                Assert.IsTrue(await BlockedInFrame("f", ContextMenuBlocked), "context menu");
                Assert.IsTrue(await BlockedInFrame("f", KeyBlocked), "keyboard");
                Assert.IsTrue(await BlockedInFrame("f", FileChooserBlocked), "file chooser");
                Assert.IsTrue(await Prevented(
                    "var e = new MouseEvent('contextmenu', { bubbles: true, cancelable: true }); document.body.dispatchEvent(e); return e.defaultPrevented;"), "context menu of the page");

                TargetView.IsKeyboardInputDisabled = false;
                Assert.IsTrue(await BlockedInFrame("f", "var received = false; doc.addEventListener('keydown', function () { received = true; });" +
                                                        "doc.body.dispatchEvent(new w.KeyboardEvent('keydown', { key: 'a', bubbles: true })); return received;"),
                              "the keyboard should be enabled again in the frame");
            });
        }

        [Test(Description = "A frame does not take the settings of the frames from a sibling frame, only from its parent")]
        public async Task SiblingFrameCannotChangeTheSettings() {
            await Run(async () => {
                TargetView.IsKeyboardInputDisabled = true;
                await Load($"<html><body><iframe id='f' srcdoc=\"{FrameContent}\"></iframe><iframe id='g' srcdoc='<p>sibling</p>'></iframe></body></html>");
                Assert.IsTrue(await BlockedInFrame("f", KeyBlocked), "the keyboard should be disabled in the frame");

                // posted by a script of the sibling frame (its Function runs in its realm, so the message comes from it)
                Assert.IsTrue(await TargetView.EvaluateScript<bool>(
                    "var g = document.getElementById('g').contentWindow;" +
                    "new g.Function(\"parent.frames[0].postMessage({ t: '__rvFrameFlags', flags: { keyboard: false } }, '*');\")(); return true;"));
                await Task.Delay(500);

                Assert.IsTrue(await InFrame("f", KeyBlocked), "the sibling frame enabled the keyboard of the frame");
            });
        }

        [Test(Description = "An editing command that the page is asked to run is run in the frame that has the focus")]
        public async Task EditCommandRunsInTheFocusedFrame() {
            await Run(async () => {
                await Load($"<html><body><iframe id='f' srcdoc=\"{FrameContent}\"></iframe></body></html>");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!await InFrame("f", "return true;") && DateTime.UtcNow < deadline) {
                    await Task.Delay(50);
                }
                Assert.IsTrue(await InFrame("f", "var text = doc.getElementById('text'); text.focus(); doc.execCommand('insertText', false, 'abc'); return text.value === 'abc';"),
                              "the text should have been typed in the frame");

                // what the native side runs when the web view cannot undo by itself
                await TargetView.EvaluateScript<bool>("window.__rvFrameFlags.execCommand('undo'); return true;");

                Assert.IsTrue(await BlockedInFrame("f", "return doc.getElementById('text').value === '';"), "the typing should have been undone in the frame");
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

        [Test(Description = "A script executed without waiting for its result, in a page whose policy (in force after the bridge looked) forbids eval, runs once")]
        public async Task ExecutedScriptRunsInAPageThatForbidsEval() {
            await Run(async () => {
                var unhandled = new ConcurrentQueue<Exception>();
                await WithUnhandledExceptionHandling(async () => {
                    await Load("<html><head><meta http-equiv='Content-Security-Policy' content=\"script-src 'unsafe-inline'\"></head><body>no eval</body></html>");

                    // the first script after the load is compiled with eval and refused: it is sent again
                    TargetView.ExecuteScript("window.ran = (window.ran || 0) + 1;");
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    int ran;
                    do {
                        ran = await TargetView.EvaluateScript<int>("return window.ran || 0;");
                    } while (ran == 0 && DateTime.UtcNow < deadline && await Delay());

                    Assert.AreEqual(1, ran);
                }, e => { unhandled.Enqueue(e); return true; });

                Assert.IsEmpty(unhandled, "the refused script was reported instead of being sent again");
            });
        }

        [Test(Description = "A script that throws an EvalError itself has run: it fails, it is not run again")]
        public async Task ScriptThrowingAnEvalErrorRunsOnce() {
            await Run(async () => {
                await Load("<html><body>eval allowed</body></html>");

                await Assertions.AssertThrows<WebViewControl.WebView.JavascriptException>(async () =>
                    await TargetView.EvaluateScript<int>("window.runs = (window.runs || 0) + 1; throw new EvalError('thrown by the script');"));

                Assert.AreEqual(1, await TargetView.EvaluateScript<int>("return window.runs;"));
            });
        }

        private static async Task<bool> Delay() {
            await Task.Delay(50);
            return true;
        }
    }
}
