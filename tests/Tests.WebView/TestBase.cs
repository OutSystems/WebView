using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NUnit.Framework;

namespace Tests {

    [TestFixture]
    public abstract class TestBase<T> where T : class, IDisposable, new() {

        private static object initLock = new object();
        private static bool initialized = false;

        private Window window;
        private T view;

        protected static string CurrentTestName => TestContext.CurrentContext.Test.Name;

        protected Task Run(Func<Task> func) => Dispatcher.UIThread.InvokeAsync(func, DispatcherPriority.Background);

        protected Task Run(Action action) => Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Background).GetTask();

        [OneTimeSetUp]
        protected Task OneTimeSetUp() {
            if (initialized) {
                return Task.CompletedTask;
            }

            if (Program.AvaloniaRunsInMainThread) {
                // started by Program.Main, in the main thread (macOS)
                initialized = true;
                return Task.CompletedTask;
            }

            if (OperatingSystem.IsMacOS()) {
                // the NSApplication can only run in the main thread of the process, which the test host does not give: the tests are skipped
                // one by one in SetUp (a fixture that is skipped in its one time setup makes the test adapter fail on the dates of its tests)
                return Task.CompletedTask;
            }

            lock (initLock) {
                if (initialized) {
                    return Task.CompletedTask;
                }

                var taskCompletionSource = new TaskCompletionSource<bool>();
                var uiThread = new Thread(() => {
                    AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();

                    Dispatcher.UIThread.Post(() => {
                        initialized = true;
                        taskCompletionSource.SetResult(true);
                    });
                    Dispatcher.UIThread.MainLoop(CancellationToken.None);
                });
                uiThread.IsBackground = true;
                // WebView2 (and the COM objects of Windows in general) need a single threaded apartment: in a multi threaded one creating the
                // environment fails with RPC_E_CHANGED_MODE ("Cannot change thread mode after it is set")
                if (OperatingSystem.IsWindows()) {
                    uiThread.SetApartmentState(ApartmentState.STA);
                }
                uiThread.Start();
                return taskCompletionSource.Task;
            }
        }

        [OneTimeTearDown]
        protected async Task OneTimeTearDown() {
            if (RunsOutsideMainThreadOnMac) {
                return;
            }

            await Run(() => {
                if (view != null) {
                    view.Dispose();
                }
                window?.Close();
            });
        }

        private static bool RunsOutsideMainThreadOnMac => OperatingSystem.IsMacOS() && !Program.AvaloniaRunsInMainThread;

        [SetUp]
        protected virtual async Task SetUp() {
            if (RunsOutsideMainThreadOnMac) {
                Assert.Ignore("On macOS the tests that use a web view run with: dotnet run --project tests/Tests.WebView (Avalonia has to run in the main thread)");
            }

            var currentTestName = CurrentTestName; // we cannot access TestContext properly in asynchronous mode

            await Run(async () => {
                window = new Window {
                    Title = "Running: " + currentTestName
                };

                if (view == null) {
                    view = CreateView();
                    window.Content = view;

                    InitializeView();

                    if (view != null) {
                        await AfterInitializeView();
                    }
                }
            });
        }

        protected Window Window => window;

        protected virtual T CreateView() {
            return new T();
        }

        protected virtual void InitializeView() => window.Show();

        protected virtual Task AfterInitializeView() {
            return Task.CompletedTask;
        }

        [TearDown]
        protected virtual async Task TearDown() {
            if (RunsOutsideMainThreadOnMac) {
                return; // skipped in SetUp
            }

            if (Debugger.IsAttached && TestContext.CurrentContext.Result.FailCount > 0) {
                if (ShowDebugConsole()) {
                    await new TaskCompletionSource<bool>().Task;
                }
            } else {
                await Run(() => {
                    if (view != null) {
                        view.Dispose();
                        view = null;
                    }
                    window.Content = null;
                    window.Close();
                });
            }
        }

        protected abstract bool ShowDebugConsole();

        protected T TargetView {
            get { return view; }
        }

        protected bool FailOnAsyncExceptions { get; set; } = !Debugger.IsAttached;

        protected void OnUnhandledAsyncException(WebViewControl.UnhandledAsyncExceptionEventArgs e) {
            if (FailOnAsyncExceptions) {
                Console.WriteLine("An async exception ocurred: " + e.Exception.ToString());
                Assert.Fail("An async exception ocurred: " + e.Exception.ToString());
            }
        }
    }
}
