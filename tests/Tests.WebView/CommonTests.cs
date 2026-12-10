using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using NUnit.Framework;
using WebViewControl;

namespace Tests.WebView {

    public class CommonTests : WebViewTestBase {

        [Test(Description = "Before navigate hook is called")]
        public async Task BeforeNavigateHookCalled() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<bool>();
                TargetView.BeforeNavigate += (request) => {
                    taskCompletionSource.SetResult(true);
                    request.Cancel();
                };
                TargetView.Address = "https://www.google.com";
                var beforeNavigateCalled = await taskCompletionSource.Task;
                Assert.IsTrue(beforeNavigateCalled, "BeforeNavigate hook was not called!");
            });
        }

        [Test(Description = "Javascript evaluation on navigated event does not block")]
        public async Task JavascriptEvaluationOnNavigatedDoesNotBlock() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<bool>();
                TargetView.Navigated += delegate {
                    TargetView.EvaluateScript<int>("1+1");
                    taskCompletionSource.SetResult(true);
                };
                await Load("<html><body></body></html>");
                var navigatedCalled = await taskCompletionSource.Task;
                Assert.IsTrue(navigatedCalled, "JS evaluation on navigated event is blocked!");
            });
        }

        [Test(Description = "Tests that the webview is disposed when host window is not shown")]
        public async Task WebViewIsDisposedWhenHostWindowIsNotShown() {
            await Run(async () => {
                var taskCompletionSource = new TaskCompletionSource<bool>();
                var view = new WebViewControl.WebView();
                view.Disposed += delegate {
                    taskCompletionSource.SetResult(true);
                };

                var window = new Window { Title = CurrentTestName };

                try {
                    window.Content = view;
                    window.Close();

                    var disposed = await taskCompletionSource.Task;
                    Assert.IsTrue(disposed);
                } finally {
                    window.Close();
                }
            });
        }

        [Test(Description = "A title and an url that the page changes without navigating (document.title, history.pushState) are reported")]
        public async Task TitleAndAddressChangesWithoutNavigationAreReported() {
            await Run(async () => {
                await Load("<html><head><title>first</title></head><body></body></html>");

                var titleChanged = new TaskCompletionSource<string>();
                TargetView.TitleChanged += () => {
                    if (TargetView.Title == "second") {
                        titleChanged.TrySetResult(TargetView.Title);
                    }
                };
                TargetView.ExecuteScript("document.title = 'second'");
                Assert.AreEqual("second", await titleChanged.Task.WaitAsync(TimeSpan.FromSeconds(10)));

                TargetView.ExecuteScript("history.pushState(null, '', 'pushed')");
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while ((TargetView.Address == null || !TargetView.Address.EndsWith("/pushed")) && DateTime.UtcNow < deadline) {
                    await Task.Delay(50);
                }
                StringAssert.EndsWith("/pushed", TargetView.Address);
            });
        }

        [Test(Description = "A new window (window.open, target=_blank) is reported as a popup, not as a navigation of the view")]
        public async Task NewWindowIsAPopupNotANavigation() {
            await Run(async () => {
                await Load("<html><body></body></html>");

                const string OpenedUrl = "https://example.invalid/opened";
                const string LinkUrl = "https://example.invalid/link";
                var popups = new Dictionary<string, TaskCompletionSource<bool>> {
                    [OpenedUrl] = new TaskCompletionSource<bool>(),
                    [LinkUrl] = new TaskCompletionSource<bool>()
                };
                var navigations = new List<string>();
                TargetView.PopupOpening += url => {
                    if (popups.TryGetValue(url, out var popup)) {
                        popup.TrySetResult(true);
                    }
                };
                TargetView.BeforeNavigate += request => navigations.Add(request.Url);

                // (without a user gesture: reported too)
                TargetView.ExecuteScript($"window.open('{OpenedUrl}')");
                await popups[OpenedUrl].Task.WaitAsync(TimeSpan.FromSeconds(10));

                // a link to a new window is a navigation without a target frame first (macOS), it must not reach BeforeNavigate
                TargetView.ExecuteScript($"var link = document.createElement('a'); link.href = '{LinkUrl}'; link.target = '_blank'; document.body.appendChild(link); link.click();");
                await popups[LinkUrl].Task.WaitAsync(TimeSpan.FromSeconds(10));

                CollectionAssert.DoesNotContain(navigations, OpenedUrl);
                CollectionAssert.DoesNotContain(navigations, LinkUrl);
            });
        }

        [Test(Description = "The address of a navigation that is cancelled or that fails is never reported: it is not the one of the document")]
        public async Task AddressOfAnUnfinishedNavigationIsNotReported() {
            await Run(async () => {
                await Load("<html><body></body></html>");
                var initialAddress = TargetView.Address;

                const string CancelledUrl = "https://example.invalid/cancelled";
                var addresses = new List<string>();
                TargetView.PropertyChanged += (_, e) => {
                    if (e.Property == WebViewControl.WebView.AddressProperty) {
                        addresses.Add((string) e.NewValue);
                    }
                };
                var cancelled = new TaskCompletionSource<bool>();
                TargetView.BeforeNavigate += request => {
                    if (request.Url == CancelledUrl) {
                        request.Cancel();
                        cancelled.TrySetResult(true);
                    }
                };

                TargetView.LoadUrl(CancelledUrl);
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(500); // what the url changes would report is posted to the UI thread

                if (OperatingSystem.IsMacOS()) {
                    // (WebView2 shows its error page for a failed navigation, with the url that failed)
                    const string FailedUrl = "http://127.0.0.1:9/failed"; // nothing listens there
                    var failed = new TaskCompletionSource<bool>();
                    TargetView.LoadFailed += (url, errorCode, frameName) => failed.TrySetResult(true);
                    TargetView.LoadUrl(FailedUrl);
                    await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.Delay(500);
                    CollectionAssert.DoesNotContain(addresses, FailedUrl);
                }

                CollectionAssert.DoesNotContain(addresses, CancelledUrl);
                Assert.AreEqual(initialAddress, TargetView.Address);
            });
        }
    }
}
