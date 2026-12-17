using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using NUnitLite;

namespace Tests {

    /// <summary>
    /// Entry point of the tests. On macOS, Avalonia (and the NSApplication under it) must run in the main thread of the process, which the
    /// test host of <c>dotnet test</c> does not give: there the tests are run with <c>dotnet run --project tests/Tests.WebView</c>, which starts Avalonia
    /// here and runs the tests (NUnitLite, any of its arguments, like <c>--where "class == Tests.WebView.LoadTests"</c>) in another thread.
    /// On Windows the tests start Avalonia in their own thread (see <see cref="TestBase{T}"/>) and run in the usual test host.
    /// </summary>
    public static class Program {

        /// <summary>True when Avalonia was started here, in the main thread: the tests must not start it.</summary>
        public static bool AvaloniaRunsInMainThread { get; private set; }

        [STAThread]
        public static int Main(string[] args) {
            if (!OperatingSystem.IsMacOS()) {
                // the same tests, without the UI thread of the main thread
                return new AutoRun(typeof(Program).Assembly).Execute(args);
            }

            AvaloniaRunsInMainThread = true;
            var exitCode = 0;
            AppBuilder.Configure<App>()
                      .UsePlatformDetect()
                      .AfterSetup(_ => Task.Run(() => {
                          try {
                              exitCode = new AutoRun(typeof(Program).Assembly).Execute(args);
                          } catch (Exception e) {
                              Console.Error.WriteLine(e);
                              exitCode = 1;
                          } finally {
                              Dispatcher.UIThread.Post(() => ((IClassicDesktopStyleApplicationLifetime)Application.Current.ApplicationLifetime).Shutdown(exitCode));
                          }
                      }))
                      .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
            return exitCode;
        }
    }
}
