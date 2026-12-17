using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    public class WebViewTestBase : TestBase<WebViewControl.WebView> {
        private readonly List<string> registeredJavascriptObjects = new();

        // shorter than the timeout of the tests (60 seconds), so the failure says what was wrong
        private static readonly TimeSpan InitializationTimeout = TimeSpan.FromSeconds(40);

        // completed when the view is initialized, or with the reason when it could not be
        private TaskCompletionSource<bool> initialization;

        protected override void InitializeView() {
            if (TargetView != null) {
                // A browser that cannot be created (no WebView2 runtime, a user data folder that cannot be used...) reports it as an unhandled async
                // exception and is never initialized: without this every test would only fail after the timeout of the whole run, without a reason.
                // It is the first subscriber: the next one fails the test, and an exception in a subscriber stops the ones that come after it.
                initialization = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                TargetView.WebViewInitialized += () => initialization.TrySetResult(true);
                TargetView.UnhandledAsyncException += OnInitializationFailed;
                TargetView.UnhandledAsyncException += OnUnhandledAsyncException;
            }
            base.InitializeView();
        }

        private void OnInitializationFailed(UnhandledAsyncExceptionEventArgs e) {
            initialization.TrySetException(new InvalidOperationException(
                $"The web view could not be initialized ({WebViewControl.WebView.NativeRuntimeVersion}): {e.Exception}", e.Exception));
        }

        protected override async Task AfterInitializeView() {
            await base.AfterInitializeView();

            var taskCompletionSource = initialization;

            try {
                var finished = await Task.WhenAny(taskCompletionSource.Task, Task.Delay(InitializationTimeout));
                if (finished != taskCompletionSource.Task) {
                    throw new TimeoutException($"The web view was not initialized after {InitializationTimeout.TotalSeconds} seconds and reported no error ({WebViewControl.WebView.NativeRuntimeVersion})");
                }
                await taskCompletionSource.Task;
            } finally {
                // only the initialization is told about the errors; the ones that come from here on are for the tests
                TargetView.UnhandledAsyncException -= OnInitializationFailed;
            }
            await Load("<html><script>;</script><body>Test page</body></html>");
        }

        protected override Task TearDown() {
            registeredJavascriptObjects.ForEach(objName => TargetView.UnregisterJavascriptObject(objName));
            registeredJavascriptObjects.Clear();

            return base.TearDown();
        }

        protected Task Load(string html) {
            var taskCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            
            void OnNavigated(string url, string frameName) {
                if (url != UrlHelper.AboutBlankUrl) {
                    TargetView.Navigated -= OnNavigated;
                    taskCompletionSource.SetResult(true);
                }
            }
            TargetView.Navigated += OnNavigated;
            TargetView.LoadHtml(html);
            return taskCompletionSource.Task;
        }

        protected async Task WithUnhandledExceptionHandling(AsyncTestDelegate action, Func<Exception, bool> onException) {
            void OnUnhandledException(UnhandledAsyncExceptionEventArgs e) {
                e.Handled = onException(e.Exception);
            }

            var failOnAsyncExceptions = FailOnAsyncExceptions;
            FailOnAsyncExceptions = false;
            TargetView.UnhandledAsyncException += OnUnhandledException;

            try {
                await action();
            } finally {
                TargetView.UnhandledAsyncException -= OnUnhandledException;
                FailOnAsyncExceptions = failOnAsyncExceptions;
            }
        }

        protected override bool ShowDebugConsole() {
            if (TargetView.IsDisposing) {
                return false;
            }
            TargetView.ShowDeveloperTools();
            return true;
        }

        protected void RegisterJavascriptObject(string name, object objectToBind, Func<Func<object>, object> interceptCall = null) {
            registeredJavascriptObjects.Add(name);
            TargetView.RegisterJavascriptObject(name, objectToBind, interceptCall);
        }

        protected Task RunScript(string script) {
            var boundChecks = registeredJavascriptObjects.Select(name => $"cefglue.checkObjectBound('{name}')");
            var html = $"<html><script>(async function() {{ await Promise.all([{string.Join(',', boundChecks)}]); {script} }})();</script><body></body></html>";

            return Load(html);
        }
    }
}
