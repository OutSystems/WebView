using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using WebViewControl;

namespace TabSwitchRepro {

    /// <summary>
    /// Opens a "TestApp" tab next to the "AppsList" tab, then switches between them, and logs (stderr, with a time stamp) the size the
    /// page of each web view sees. Run with WEBVIEW_NATIVE_TRACE=1 to also get the native trace (host bounds, frames, windows).
    /// The page records every size it was laid out with ("a -> b"): after a switch it must not change (a view that is parked with another size than the host has is laid out twice).
    /// </summary>
    class Program {

        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private const string Page = "<html><body style='margin:0;background:#1e1e1e;color:#ddd;font:20px sans-serif'>" +
                                    "<div id='t'>__NAME__</div><script>window.__sizes=[innerWidth+'x'+innerHeight];addEventListener('resize',function(){window.__sizes.push(innerWidth+'x'+innerHeight)})</script></body></html>";

        [STAThread]
        static int Main(string[] args) {
            AppBuilder.Configure<TestApplication>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
            return 0;
        }

        internal static void Log(string message) => Console.Error.WriteLine($"[repro {Clock.ElapsedMilliseconds,6} ms] {message}");

        internal class TestApplication : Application {
            public override void Initialize() => Styles.Add(new FluentTheme());

            public override void OnFrameworkInitializationCompleted() {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                    WebView.Settings.BackgroundColor = System.Drawing.Color.FromArgb(0x1e, 0x1e, 0x1e);
                    var window = new Window { Width = 1000, Height = 700, Title = "TabSwitchRepro" };
                    desktop.MainWindow = window;
                    window.Opened += (_, _) => _ = Run(window);
                }
                base.OnFrameworkInitializationCompleted();
            }
        }

        private static WebView CreateView(string name) {
            var view = new WebView();
            view.LoadHtml(Page.Replace("__NAME__", name));
            return view;
        }

        private static async Task Run(Window window) {
            var tabs = new TabControl();
            window.Content = tabs;

            var appsList = CreateView("AppsList");
            tabs.Items.Add(new TabItem { Header = "AppsList", Content = appsList });
            tabs.SelectedIndex = 0;

            WebView testApp = null;
            var sampler = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            sampler.Tick += async (_, _) => {
                Log($"sizes seen: apps list={await Size(appsList)} test app={(testApp == null ? "-" : await Size(testApp))} | selected={((TabItem)tabs.SelectedItem).Header}");
            };
            sampler.Start();

            await Task.Delay(3000);
            Log("ACTION open TestApp");
            testApp = CreateView("TestApp");
            tabs.Items.Add(new TabItem { Header = "TestApp", Content = testApp });
            tabs.SelectedIndex = 1;

            for (var i = 0; i < 3; i++) {
                await Task.Delay(3000);
                Log("ACTION switch to AppsList");
                tabs.SelectedIndex = 0;
                await Task.Delay(3000);
                Log("ACTION switch to TestApp");
                tabs.SelectedIndex = 1;
            }

            await Task.Delay(1000);
            sampler.Stop();
            ((IClassicDesktopStyleApplicationLifetime)Application.Current.ApplicationLifetime).Shutdown();
        }

        private static async Task<string> Size(WebView view) {
            try {
                return await view.EvaluateScript<string>("return __sizes.join(' -> ')");
            } catch (Exception e) {
                return "error " + e.GetType().Name;
            }
        }
    }
}
