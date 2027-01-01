using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl;
using JavascriptException = WebViewControl.WebView.JavascriptException;

namespace Tests.WebView {

    public class JavascriptEvaluation : WebViewTestBase {

        [Test(Description = "A simple script evaluates correctly")]
        public async Task EvaluateSimpleScript() {
            await Run(async () => {
                var result = await TargetView.EvaluateScript<int>("return 2+1");
                Assert.AreEqual(3, result);
            });
        }

        [Test(Description = "A simple script evaluates correctly")]
        public async Task EvaluateSimpleScriptFunction() {
            await Run(async () => {
                TargetView.ExecuteScript("window.simpleFunction = function(a,b) {return a+b};");
                var result = await TargetView.EvaluateScriptFunction<int>("simpleFunction", "2", "1");
                Assert.AreEqual(3, result);
            });
        }

        [Test(Description = "The order of the executed scripts is respected")]
        public async Task ExecutionOrderIsRespected() {
            await Run(async() => {
                try {
                    TargetView.ExecuteScript("x = ''");
                    var expectedResult = "";
                    // queue 10000 scripts
                    for (var i = 0; i < 10000; i++) {
                        TargetView.ExecuteScript($"x += '{i},'");
                        expectedResult += i + ",";
                    }
                    var result = await TargetView.EvaluateScript<string>("return x");
                    Assert.AreEqual(expectedResult, result);

                    TargetView.ExecuteScript("x = '-'");
                    result = await TargetView.EvaluateScript<string>("return x");
                    Assert.AreEqual("-", result);

                } finally {
                    await TargetView.EvaluateScript<bool>("delete x");
                }
            });
        }

        [Test(Description = "Evaluation of complex objects returns the expected results")]
        public async Task ComplexObjectsEvaluation() {
            await Run(async () => {
                var result = await TargetView.EvaluateScript<TestObject>("return ({ Name: 'Snows', Age: 32, Parent: { Name: 'Snows Parent', Age: 60 }, Kind: 2 })");
                Assert.IsNotNull(result);
                Assert.AreEqual("Snows", result.Name);
                Assert.AreEqual(32, result.Age);
                Assert.IsNotNull(result.Parent);
                Assert.AreEqual("Snows Parent", result.Parent.Name);
                Assert.AreEqual(60, result.Parent.Age);
                Assert.AreEqual(Kind.C, result.Kind);
            });
        }

        [Test(Description = "Evaluation of scripts with errors returns stack and message details")]
        public async Task EvaluationErrorsContainsMessageAndJavascriptStack() {
            await Run(async () => {
                var exception = await Assertions.AssertThrows<JavascriptException>(async () => await TargetView.EvaluateScript<int>("(function foo() { (function bar() { throw new Error('ups'); })() })()"));
                
                Assert.AreEqual("Error: ups", exception.Message);
                var stack = exception.StackTrace.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                Assert.Greater(stack.Length, 2);
                // the html is served from the local scheme of the web view; WebKit gives no location to the frames of evaluated code, only the
                // function name, the V8 of WebView2 does
                var location = OperatingSystem.IsWindows() ? @" in (embedded|custom|local)://\S+:line \d+" : @"( in (embedded|custom|local)://\S+:line \d+)?";
                StringAssert.IsMatch(@"^   at bar" + location, stack.ElementAt(0));
                StringAssert.IsMatch(@"^   at foo" + location, stack.ElementAt(1));
            });
        }

        [Test(Description = "Evaluation of scripts includes evaluated function but not args")]
        public async Task EvaluationErrorsContainsEvaluatedJavascript() {
            await Run(async () => {
                var exception = await Assertions.AssertThrows<JavascriptException>(async () => await TargetView.EvaluateScriptFunction<int>("Math.min", "123", "(function() { throw new Error() })()"));

                var stack = exception.StackTrace.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                Assert.Greater(stack.Length, 1);
                StringAssert.StartsWith("   at Math.min in eval", stack.ElementAt(0));
                StringAssert.DoesNotContain("123", stack.ElementAt(0));
            });
        }

        [Test(Description = "Evaluation of scripts with comments, json objects, and var declarations")]
        public async Task ScriptsWithComplexSyntaxAreEvaluated() {
            await Run(async () => {
                var result = await TargetView.EvaluateScript<int>("return 2+1 // some comments");
                Assert.AreEqual(3, result);

                result = await TargetView.EvaluateScript<int>("var x = 1; return 5");
                Assert.AreEqual(5, result);

                var resultObj = await TargetView.EvaluateScript<TestObject>("return ({ Name: 'Snows', Age: 32})");
                Assert.IsNotNull(resultObj);
            });
        }

        [Test(Description = "Evaluation of scripts timesout after timeout elapsed")]
        public async Task EvaluationTimeoutIsThrown() {
            await Run(async () => {
                var exception = await Assertions.AssertThrows<JavascriptException>(
                    async() => await TargetView.EvaluateScript<int>("var start = new Date().getTime(); while((new Date().getTime() - start) < 150);", timeout: TimeSpan.FromMilliseconds(50)));
                StringAssert.Contains("Timeout", exception.Message);
            });
        }

        [Test(Description = "A script that does not parse fails its own call and does not take the scripts sent with it down")]
        public async Task SyntaxErrorFailsOnlyItsOwnEvaluation() {
            await Run(async () => {
                TargetView.ExecuteScript("window.syntaxNeighbour = 1;");
                var broken = TargetView.EvaluateScript<int>("return (", timeout: TimeSpan.FromSeconds(5));
                var healthy = TargetView.EvaluateScript<int>("return window.syntaxNeighbour + 1", timeout: TimeSpan.FromSeconds(5));

                Assert.AreEqual(2, await healthy);
                var exception = await Assertions.AssertThrows<JavascriptException>(async () => await broken);
                // it must be the reason, not the timeout that would also end the wait
                StringAssert.DoesNotContain("Timeout", exception.Message);
            });
        }

        [Test(Description = "Scripts run in the order they were queued, whatever their kind")]
        public async Task ScriptsRunInQueueOrder() {
            await Run(async () => {
                TargetView.ExecuteScript("window.queueOrder = 1;");
                var before = TargetView.EvaluateScript<int>("return window.queueOrder", timeout: TimeSpan.FromSeconds(5));
                TargetView.ExecuteScript("window.queueOrder = 2;");
                var after = TargetView.EvaluateScript<int>("return window.queueOrder", timeout: TimeSpan.FromSeconds(5));

                Assert.AreEqual(1, await before, "the evaluation queued before the change must not see it");
                Assert.AreEqual(2, await after);
            });
        }

        [Test(Description = "The scripts that wait for a web view that could not be created fail with the reason")]
        public async Task ScriptsFailWhenTheWebViewCannotBeCreated() {
            await Run(async () => {
                using var view = new WebViewControl.WebView();
                var evaluation = view.EvaluateScript<int>("return 1", timeout: TimeSpan.FromSeconds(30));
                var reason = new InvalidOperationException("creation failed for the test");

                ((WebViewControl.Native.INativeBrowserOwner) view).OnBrowserCreationFailed(reason);

                var exception = await Assertions.AssertThrows<InvalidOperationException>(async () => await evaluation);
                Assert.AreSame(reason, exception);
            });
        }

        [Test(Description = "A script that comes after the creation of the web view failed fails at once with the reason, instead of waiting for the timeout")]
        public async Task ScriptsAfterACreationFailureFailAtOnce() {
            await Run(async () => {
                using var view = new WebViewControl.WebView();
                var reason = new InvalidOperationException("creation failed for the test");

                ((WebViewControl.Native.INativeBrowserOwner) view).OnBrowserCreationFailed(reason);

                var exception = await Assertions.AssertThrows<InvalidOperationException>(async () => await view.EvaluateScript<int>("return 1", timeout: TimeSpan.FromSeconds(30)));
                Assert.AreSame(reason, exception);
            });
        }

        [Test(Description = "A message of the page that is not what the bridge posts is dropped, without raising an error in the application")]
        public async Task MalformedBridgeMessagesAreDropped() {
            var raised = new System.Collections.Generic.List<Exception>();
            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    var owner = (WebViewControl.Native.INativeBrowserOwner) TargetView;
                    foreach (var message in new[] { "hello", "1", "[]", "null", "{\"t\":\"call\"}", "{\"t\":\"call\",\"id\":\"x\"}", "{\"t\":\"bind\"}", "{\"t\":\"res\"}", "{\"t\":5}" }) {
                        owner.OnScriptMessage(message);
                    }

                    // what the bridge posts keeps working
                    Assert.AreEqual(2, await TargetView.EvaluateScript<int>("return 1 + 1"));
                    Assert.IsEmpty(raised);
                },
                e => {
                    raised.Add(e);
                    return true;
                });
            });
        }

        [Test(Description = "The files that are dropped fill the array that was given when the drag started, and a drop without a drag is ignored")]
        public async Task DroppedFilesFillTheDraggedPaths() {
            await Run(async () => {
                var owner = (WebViewControl.Native.INativeBrowserOwner) TargetView;
                string[] reported = null;
                var raised = 0;
                TargetView.FilesDragging += paths => {
                    raised++;
                    reported = paths;
                };

                owner.OnExternalFilesDropped(new[] { "ignored" }); // no drag before
                owner.OnScriptMessage("{\"t\":\"filedrag\",\"count\":0}");
                Assert.AreEqual(0, raised);

                owner.OnScriptMessage("{\"t\":\"filedrag\",\"count\":2}");
                Assert.AreEqual(1, raised);
                Assert.AreEqual(2, reported.Length);

                owner.OnExternalFilesDropped(new[] { "a", "b" });
                CollectionAssert.AreEqual(new[] { "a", "b" }, reported);
            });
        }

        [Test(Description = "An evaluation that is in flight when the page is replaced fails: a default value would look like a result")]
        public async Task EvaluationInFlightDuringANavigationFails() {
            await Run(async () => {
                var evaluation = TargetView.EvaluateScript<bool>("window.evaluationStarted = true; return new Promise(function () {})", timeout: TimeSpan.FromSeconds(20));
                // the scripts are sent in order: when this one answers, the first one runs in the page and waits there
                Assert.IsTrue(await TargetView.EvaluateScript<bool>("return window.evaluationStarted === true"), "the evaluation did not start");

                await Load("<html><body>another page</body></html>");

                var exception = await Assertions.AssertThrows<JavascriptException>(async () => await evaluation);
                // it must be the abort of the navigation, not the timeout that would also end the wait
                StringAssert.StartsWith("ContextReleased", exception.Message);
            });
        }

        [Test(Description = "A terminated render process is reported with what is known about it, to be able to understand why it ended")]
        public async Task RenderProcessTerminationIsReportedWithDetails() {
            var reported = new TaskCompletionSource<Exception>();
            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    ((WebViewControl.Native.INativeBrowserOwner) TargetView).OnProcessTerminated(WebViewControl.Native.ProcessTerminationReason.Crashed, "kind RenderProcessExited, exit code 5");

                    var exception = await reported.Task;
                    Assert.IsInstanceOf<WebViewControl.RenderProcessCrashedException>(exception);
                    StringAssert.Contains("kind RenderProcessExited, exit code 5", exception.Message);
                    StringAssert.Contains("termination 1 of this view", exception.Message);
                    StringAssert.Contains(WebViewControl.WebView.NativeRuntimeVersion, exception.Message);
                },
                e => {
                    reported.TrySetResult(e);
                    return true;
                });
            });
        }

        [Test(Description = "A script that was not sent yet when the process of the page ends fails: it was for the page that is gone, it must not run in the next one")]
        public async Task ScriptQueuedWhenTheProcessEndsFails() {
            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    var evaluation = TargetView.EvaluateScript<int>("return 1 + 1");
                    // (the scripts are sent from a call that is posted to the UI thread: this one is still queued)
                    ((WebViewControl.Native.INativeBrowserOwner) TargetView).OnProcessTerminated(WebViewControl.Native.ProcessTerminationReason.Crashed, "kind RenderProcessExited");

                    var exception = await Assertions.AssertThrows<JavascriptException>(async () => await evaluation);
                    StringAssert.StartsWith("ContextReleased", exception.Message);
                },
                e => true); // the termination itself is reported as an unhandled exception
            });
        }

        [TestCase(0)]
        [TestCase(300)]
        [Test(Description = "A script executed without waiting for its result that cannot be compiled is reported once, also when many scripts follow it")]
        public async Task ExecutedScriptThatCannotBeCompiledIsReported(int scriptsAfter) {
            await Run(async () => {
                var reported = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
                await WithUnhandledExceptionHandling(async () => {
                    TargetView.ExecuteScript("window.before = 1;");
                    TargetView.ExecuteScript("return (");
                    for (var i = 0; i < scriptsAfter; i++) {
                        TargetView.ExecuteScript("window.after = (window.after || 0) + 1;");
                    }
                    // run after all of them: the page has reported on them by then
                    Assert.AreEqual(scriptsAfter, await TargetView.EvaluateScript<int>("return window.after || 0;"));
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (reported.IsEmpty && DateTime.UtcNow < deadline) {
                        await Task.Delay(50);
                    }
                    await Task.Delay(200);
                }, e => { reported.Enqueue(e); return true; });

                Assert.AreEqual(1, reported.Count, string.Join(Environment.NewLine, reported));
                StringAssert.Contains("SyntaxError", reported.Single().ToString());
            });
        }

        [Test(Description = "WebView2: a view whose browser process ended is created again in a new one, and loads what the handler of the termination loads")]
        public async Task BrowserProcessExitCreatesTheViewAgain() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                await Load("<html><body>before</body></html>");
                await EndBrowserProcess(onTermination: _ => TargetView.LoadHtml("<html><body>after</body></html>"));
                Assert.AreEqual("after", await WaitForPageText(BodyTextScript, "after"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        [Test(Description = "WebView2: what the application asks after the browser process ended, before its end is handled, does not throw, and the page it loads (or reloads) is the one the new web view shows")]
        public async Task CallsBeforeTheBrowserProcessExitIsHandledDoNotThrow(bool reload) {
            IgnoreUnlessWebView2();
            await Run(async () => {
                if (reload) {
                    await LoadEmbeddedPage();
                } else {
                    await Load("<html><body>before</body></html>");
                }
                var browser = (WebViewControl.Native.Win.WinBrowser) TargetView.NativeBrowser;
                var processId = browser.BrowserProcessId;

                var initializedAgain = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                TargetView.WebViewInitialized += () => initializedAgain.TrySetResult(true);
                var endNotHandledYet = false;
                await WithUnhandledExceptionHandling(async () => {
                    // in the UI thread, where ProcessFailed is posted: it is not handled before these calls, the web view they reach is dead.
                    // (polled with Sleep: a wait of the process, in this STA thread, would pump the messages that deliver ProcessFailed)
                    using (var process = System.Diagnostics.Process.GetProcessById((int) processId)) {
                        process.Kill();
                        var deadline = DateTime.UtcNow.AddSeconds(10);
                        while (!process.HasExited && DateTime.UtcNow < deadline) {
                            System.Threading.Thread.Sleep(10);
                        }
                        Assert.IsTrue(process.HasExited, "The browser process did not end");
                    }
                    endNotHandledYet = browser.IsCreated;
                    browser.Focus();
                    _ = browser.Address;
                    _ = browser.Title;
                    _ = browser.CanGoBack;
                    _ = browser.CanGoForward;
                    browser.GoBack();
                    browser.GoForward();
                    browser.ZoomFactor = 1.5;
                    browser.RunScript("1");
                    if (reload) {
                        TargetView.Reload();
                    } else {
                        TargetView.LoadResource(new ResourceUrl(GetType().Assembly, "Resources", "EmbeddedHtml.html"));
                    }

                    await WaitFor(initializedAgain.Task, "The web view was not initialized again");
                }, e => e is RenderProcessCrashedException || e is RenderProcessKilledException);

                Assert.AreEqual("test", await WaitForPageText(EmbeddedPageTextScript, "test"));
                Assert.AreEqual(1.5, browser.ZoomFactor, "the zoom set meanwhile applies to the new web view");
                if (!endNotHandledYet) {
                    // (the view was created again: the next tests are not affected)
                    Assert.Inconclusive("The end of the browser process was handled before the calls: they did not reach the dead web view");
                }
            });
        }

        [Test(Description = "WebView2: a reload asked by the handler of the termination of the browser process loads the page again in the new web view")]
        public async Task ReloadAfterBrowserProcessExitLoadsThePageAgain() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                await LoadEmbeddedPage();

                // reloads asked while the web view is created again are done once
                await EndBrowserProcess(onTermination: _ => {
                    TargetView.Reload();
                    TargetView.Reload();
                });
                Assert.AreEqual("test", await WaitForPageText(EmbeddedPageTextScript, "test"));
            });
        }

        [Test(Description = "WebView2: a reload asked after the browser process ended again, before the reloaded page committed, loads the page again and not a blank one")]
        public async Task ReloadAfterTheBrowserProcessEndedAgainBeforeThePageCommittedLoadsThePageAgain() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                await LoadEmbeddedPage();

                // the new web view is killed as soon as it is initialized: the page that was reloaded has not committed yet, its address is blank
                await EndBrowserProcess(onTermination: _ => TargetView.Reload(), terminations: 2);
                Assert.AreEqual("test", await WaitForPageText(EmbeddedPageTextScript, "test"));
            });
        }

        [Test(Description = "WebView2: the page that the application loads after the browser process ended is the one loaded again when the process ends before it commits")]
        public async Task ReloadAfterTheBrowserProcessEndedBeforeThePageLoadedAfterItCommittedLoadsThatPage() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                await Load("<html><body>before</body></html>");

                // the first termination loads another page, which does not commit before the new web view is killed: the second one reloads it
                await EndBrowserProcess(
                    onTermination: termination => {
                        if (termination == 1) {
                            TargetView.LoadHtml("<html><body>after</body></html>");
                        } else {
                            TargetView.Reload();
                        }
                    },
                    terminations: 2);
                Assert.AreEqual("after", await WaitForPageText(BodyTextScript, "after"));
            });
        }

        [Test(Description = "WebView2: a reload asked once the web view is created again, before its page is loaded (the application did not ask for one before), loads the page that was shown and not the blank one")]
        public async Task ReloadOfTheNewWebViewBeforeItsPageLoadedLoadsThePageAgain() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                await LoadEmbeddedPage();

                // the handler of the termination does nothing: no reload is pending, so the new web view stays on the blank page until the application reloads
                // (the page is only loaded again by that reload: when it reloads the blank page the test fails because the page is never loaded)
                await EndBrowserProcess(onTermination: _ => { }, onLastInitialized: () => TargetView.Reload());
                Assert.AreEqual("test", await WaitForPageText(EmbeddedPageTextScript, "test"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        [Test(Description = "WebView2: the confirmation of leaving a page that has a beforeunload handler is accepted, and not shown to the application as a dialog of the page, so its navigation is not lost")]
        public async Task NavigationLeavesAPageWithABeforeUnloadHandler(bool applicationHandlesDialogs) {
            IgnoreUnlessWebView2();
            await Run(async () => {
                string dialogShown = null;
                if (applicationHandlesDialogs) {
                    // (a subscriber that never closes the dialog: the navigation would wait for it)
                    TargetView.JavacriptDialogShown += (text, closeDialog) => dialogShown = text ?? "";
                }
                await Load("<html><body>before<script>window.addEventListener('beforeunload', function (e) { e.preventDefault(); e.returnValue = ''; });</script></body></html>");

                // the page only shows the confirmation after the user interacted with it (a script cannot make that gesture)
                var browser = (WebViewControl.Native.Win.WinBrowser) TargetView.NativeBrowser;
                foreach (var type in new[] { "mousePressed", "mouseReleased" }) {
                    await browser.CallProtocolAsync("Input.dispatchMouseEvent", $"{{\"type\":\"{type}\",\"x\":5,\"y\":5,\"button\":\"left\",\"clickCount\":1}}");
                }

                var navigated = WaitForNavigation();
                TargetView.LoadHtml("<html><body>after</body></html>");
                await WaitFor(navigated, "The navigation was cancelled by the confirmation of leaving the page (Navigated was not raised)");
                Assert.AreEqual("after", await WaitForPageText(BodyTextScript, "after"));
                Assert.AreEqual(1, browser.AcceptedLeavePageConfirmations, "The page did not ask to confirm leaving it (the test did not exercise it)");
                Assert.IsNull(dialogShown, "the confirmation of leaving the page was shown to the application as a dialog of the page");
            });
        }

        [Test(Description = "WebView2: a browser process that keeps ending is not started again forever: after 3 restarts within a minute the view is not created again, and what waits for it fails with the reason")]
        public async Task BrowserProcessThatKeepsEndingIsNotStartedAgainForever() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                var browser = (WebViewControl.Native.Win.WinBrowser) TargetView.NativeBrowser;
                var initializations = 0;
                var terminations = 0;
                var notCreatedAgain = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

                // every new web view ends as soon as it is initialized: 4 terminations within a minute, the fourth is not restarted
                void OnInitialized() {
                    if (++initializations <= 3) {
                        System.Diagnostics.Process.GetProcessById((int) browser.BrowserProcessId).Kill();
                    }
                }
                TargetView.WebViewInitialized += OnInitialized;
                try {
                    await WithUnhandledExceptionHandling(async () => {
                        System.Diagnostics.Process.GetProcessById((int) browser.BrowserProcessId).Kill();
                        await WaitFor(notCreatedAgain.Task, "The view was not given up after the browser process kept ending");

                        var exception = await Assertions.AssertThrows<InvalidOperationException>(async () => await TargetView.EvaluateScript<int>("return 1", timeout: TimeSpan.FromSeconds(30)));
                        Assert.AreSame(await notCreatedAgain.Task, exception, "what waits for the view fails with the reason it is not created again");
                    },
                    e => {
                        if (e is RenderProcessCrashedException || e is RenderProcessKilledException) {
                            terminations++;
                        } else if (e is InvalidOperationException && e.Message.Contains("is not created again")) {
                            notCreatedAgain.TrySetResult(e);
                        }
                        return true;
                    });
                } finally {
                    TargetView.WebViewInitialized -= OnInitialized;
                }

                Assert.AreEqual(4, terminations, "every termination is reported");
                Assert.AreEqual(3, initializations, "the view is created again 3 times, not after the fourth termination");
                Assert.IsFalse(browser.IsCreated);
            });
        }

        [Test(Description = "WebView2: an environment whose browser process ended is not given to the views created after it, also when no view handled the end (its only view was disposed before)")]
        public async Task EnvironmentWhoseBrowserProcessEndedUnhandledIsNotReused() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                // the views that ignore certificate errors have their own environment: no other view of the tests shares it
                var (first, firstWindow) = await ShowViewIgnoringCertificateErrors();
                var processId = ((WebViewControl.Native.Win.WinBrowser) first.NativeBrowser).BrowserProcessId;
                try {
                    Assert.IsTrue(WebViewControl.Native.Win.WinBrowser.IsEnvironmentKept(ignoreCertificateErrors: true));

                    // killed and disposed in the same turn of the UI thread: the ProcessFailed of the view, posted to it, never reaches it
                    // (polled with Sleep: a wait of the process, in this STA thread, would pump the messages that deliver it)
                    using (var process = System.Diagnostics.Process.GetProcessById((int) processId)) {
                        process.Kill();
                        var deadline = DateTime.UtcNow.AddSeconds(10);
                        while (!process.HasExited && DateTime.UtcNow < deadline) {
                            System.Threading.Thread.Sleep(10);
                        }
                        Assert.IsTrue(process.HasExited, "The browser process did not end");
                    }
                    first.Dispose();
                } finally {
                    firstWindow.Close();
                }

                var evictionDeadline = DateTime.UtcNow.AddSeconds(20);
                while (WebViewControl.Native.Win.WinBrowser.IsEnvironmentKept(ignoreCertificateErrors: true) && DateTime.UtcNow < evictionDeadline) {
                    await Task.Delay(100);
                }
                Assert.IsFalse(WebViewControl.Native.Win.WinBrowser.IsEnvironmentKept(ignoreCertificateErrors: true), "The environment whose browser process ended is still given to new views");

                var (second, secondWindow) = await ShowViewIgnoringCertificateErrors();
                try {
                    Assert.AreNotEqual(processId, ((WebViewControl.Native.Win.WinBrowser) second.NativeBrowser).BrowserProcessId);

                    // a page of the application: the blank page of a new view has no script context on WebView2 (about: is not bridged)
                    var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    second.Navigated += (url, frameName) => {
                        if (url != UrlHelper.AboutBlankUrl) {
                            loaded.TrySetResult(true);
                        }
                    };
                    second.LoadHtml("<html><body>second</body></html>");
                    await WaitFor(loaded.Task, "The page of the new view was not loaded (Navigated was not raised)");
                    Assert.AreEqual(2, await second.EvaluateScript<int>("return 1 + 1", timeout: TimeSpan.FromSeconds(30)));
                } finally {
                    second.Dispose();
                    secondWindow.Close();
                }
            });
        }

        [Test(Description = "WebView2: a download asked by the page is cancelled: nothing is written to the Downloads folder of the user")]
        public async Task DownloadsAreCancelled() {
            IgnoreUnlessWebView2();
            await Run(async () => {
                var browser = (WebViewControl.Native.Win.WinBrowser) TargetView.NativeBrowser;
                var fileName = "webview-test-" + Guid.NewGuid().ToString("N") + ".txt";
                var downloadsFolder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

                await Load($"<html><body><a id='download' href='data:text/plain,downloaded' download='{fileName}'>download</a></body></html>");
                // (in the page that was loaded: RunScript loads a document of its own)
                Assert.IsTrue(await TargetView.EvaluateScript<bool>("document.getElementById('download').click(); return true"));

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (browser.CancelledDownloads == 0 && DateTime.UtcNow < deadline) {
                    await Task.Delay(100);
                }
                Assert.AreEqual(1, browser.CancelledDownloads, "The download was not started, or not cancelled");
                await Task.Delay(500); // (a download that was not cancelled is written meanwhile)
                Assert.IsFalse(System.IO.File.Exists(System.IO.Path.Combine(downloadsFolder, fileName)), "The download was written to the Downloads folder");
            });
        }

        /// <summary>
        /// Shows another view that ignores certificate errors, in its own window, and waits for it to be initialized.
        /// </summary>
        private async Task<(WebViewControl.WebView view, Avalonia.Controls.Window window)> ShowViewIgnoringCertificateErrors() {
            var view = new WebViewControl.WebView { IgnoreCertificateErrors = true };
            var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.WebViewInitialized += () => initialized.TrySetResult(true);
            var window = new Avalonia.Controls.Window { Title = CurrentTestName, Content = view };
            window.Show();
            await WaitFor(initialized.Task, "The other view was not initialized");
            return (view, window);
        }

        private const string EmbeddedPageTextScript = "return document.documentElement.innerText";

        // the document of the page may not have a body yet
        private const string BodyTextScript = "return document.body ? document.body.textContent : ''";

        private async Task LoadEmbeddedPage() {
            var loaded = WaitForNavigation();
            TargetView.LoadResource(new ResourceUrl(GetType().Assembly, "Resources", "EmbeddedHtml.html"));
            await loaded;
        }

        /// <summary>
        /// Ends the browser process of the view <paramref name="terminations"/> times (the web view created after each one is ended as soon as it is
        /// initialized, but the last) and waits for the last new web view to be initialized and to load a page. <paramref name="onLastInitialized"/> runs when the
        /// last one is initialized, before its page is loaded. <paramref name="onTermination"/> runs
        /// in the handler of each termination (with its number, from 1), as the application would react to it, while the web view of the ended process is dead.
        /// </summary>
        private async Task EndBrowserProcess(Action<int> onTermination, int terminations = 1, Action onLastInitialized = null) {
            var browser = (WebViewControl.Native.Win.WinBrowser) TargetView.NativeBrowser;
            var processId = browser.BrowserProcessId;
            Assert.AreNotEqual(0u, processId);

            var lastInitialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastNavigated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initializations = 0;
            var reportedTerminations = 0;
            var addressesWhenKilledAgain = new System.Collections.Generic.List<string>();

            // both run in the UI thread, and the navigation of a web view is reported after its initialization
            void OnInitialized() {
                if (++initializations < terminations) {
                    addressesWhenKilledAgain.Add(browser.Address);
                    System.Diagnostics.Process.GetProcessById((int) browser.BrowserProcessId).Kill();
                } else {
                    onLastInitialized?.Invoke(); // (the web view is initialized, its page is not loaded yet)
                    lastInitialized.TrySetResult(true);
                }
            }
            void OnNavigated(string url, string frameName) {
                if (initializations >= terminations && url != UrlHelper.AboutBlankUrl) {
                    lastNavigated.TrySetResult(true);
                }
            }
            TargetView.WebViewInitialized += OnInitialized;
            TargetView.Navigated += OnNavigated;

            await WithUnhandledExceptionHandling(async () => {
                System.Diagnostics.Process.GetProcessById((int) processId).Kill();
                await WaitFor(lastInitialized.Task, "The web view was not initialized again");
                await WaitFor(lastNavigated.Task, "The page of the new web view was not loaded (Navigated was not raised)");
            },
            e => {
                if (e is RenderProcessCrashedException || e is RenderProcessKilledException) {
                    onTermination(++reportedTerminations);
                }
                return true;
            });
            TargetView.WebViewInitialized -= OnInitialized;
            TargetView.Navigated -= OnNavigated;

            Assert.AreEqual(terminations, reportedTerminations, "Every termination of the browser process should be reported");
            Assert.AreNotEqual(processId, browser.BrowserProcessId);
            // the case of a web view that ends before its page commits is only tested when it was killed before that
            foreach (var address in addressesWhenKilledAgain) {
                Assert.That(address, Is.Null.Or.Empty.Or.EqualTo(UrlHelper.AboutBlankUrl), "The web view should have been killed before the page it was loading committed");
            }
        }

        private static async Task WaitFor(Task task, string timeoutMessage) {
            try {
                await task.WaitAsync(TimeSpan.FromSeconds(30));
            } catch (TimeoutException) {
                Assert.Fail($"{timeoutMessage} in 30 seconds");
            }
        }

        /// <summary>
        /// The text the script returns once the page shows it: the new web view loads its page after it is initialized.
        /// </summary>
        private async Task<string> WaitForPageText(string script, string expected) {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            var text = await TargetView.EvaluateScript<string>(script);
            while (text != expected && DateTime.UtcNow < deadline) {
                await Task.Delay(100);
                text = await TargetView.EvaluateScript<string>(script);
            }
            return text;
        }

        private static void IgnoreUnlessWebView2() {
            if (!OperatingSystem.IsWindows()) {
                Assert.Ignore("WebView2 only: WKWebView has no browser process of its own");
            }
        }

        private Task WaitForNavigation() {
            var navigated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNavigated(string url, string frameName) {
                if (url != UrlHelper.AboutBlankUrl) {
                    TargetView.Navigated -= OnNavigated;
                    navigated.TrySetResult(true);
                }
            }
            TargetView.Navigated += OnNavigated;
            return navigated.Task;
        }

        [Test(Description = "Evaluation of null returns empty array when result is array type")]
        public async Task EvaluationReturnsEmptyArraysWhenNull() {
            await Run(async () => {
                var result = await TargetView.EvaluateScript<int[]>("null");
                Assert.IsNotNull(result);
                Assert.AreEqual(0, result.Length);
            });
        }

        [Test(Description = "Unhandled Exception event is called when an async error occurs")]
        public async Task UnhandledExceptionEventIsCalled() {
            const string ExceptionMessage = "nooo";

            var taskCompletionSource = new TaskCompletionSource<Exception>();
            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    TargetView.ExecuteScript($"throw new Error('{ExceptionMessage}')");

                    var result = await TargetView.EvaluateScript<int>("return 1+1"); // force exception to occur
                    Assert.AreEqual(2, result, "Result should not be affected");

                    await taskCompletionSource.Task;
                    var exception = taskCompletionSource.Task.Result;

                    StringAssert.Contains(ExceptionMessage, exception.Message);
                },
                e => {
                    taskCompletionSource.SetResult(e);
                    return true;
                });
            });
        }

        [Test(Description = "Javascript async errors throw unhandled exception")]
        public async Task JavascriptAsyncErrorsThrowUnhandledException() {
            const string ExceptionMessage = "nooo";

            var taskCompletionSource = new TaskCompletionSource<Exception>();

            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    TargetView.ExecuteScript($"function foo() {{ throw new Error('{ExceptionMessage}'); }}; setTimeout(function() {{ foo(); }}, 1); ");

                    await taskCompletionSource.Task;
                    var exception = taskCompletionSource.Task.Result;

                    StringAssert.Contains(ExceptionMessage, exception.Message);

                    var stack = exception.StackTrace.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                    Assert.AreEqual(2, stack.Length);
                    // the html is served from the local scheme of the web view; WebKit gives no location to the frames of evaluated code, only the function name
                    var fooLocation = OperatingSystem.IsWindows() ? @" in (embedded|custom|local)://\S+:line 1" : @"( in (embedded|custom|local)://\S+:line 1)?";
                    StringAssert.IsMatch(@"^   at foo" + fooLocation, stack.ElementAt(0), "Found " + stack.ElementAt(0));
                    // the anonymous callback is named by the engine: <anonymous> by WebKit, eval by the V8 of WebView2 (the code comes from an evaluation)
                    StringAssert.IsMatch(@"^   at (<anonymous>|eval)( in (embedded|custom|local)://\S+:line 1)?", stack.ElementAt(1), "Found " + stack.ElementAt(1));
                },
                e => {
                    taskCompletionSource.SetResult(e);
                    return true;
                });
            });
        }
    }
}
