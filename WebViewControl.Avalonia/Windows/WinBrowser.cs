using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace WebViewControl.Native.Win {

    /// <summary>
    /// Completes a request received through <see cref="CoreWebView2.WebResourceRequested"/>.
    /// </summary>
    internal sealed class WinResourceRequest : ResourceRequest {

        private readonly WinBrowser browser;
        private readonly CoreWebView2WebResourceRequestedEventArgs args;
        private readonly CoreWebView2Deferral deferral;
        private int completed;

        public WinResourceRequest(WinBrowser browser, CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2Deferral deferral, string url, string method, NameValueCollection headers) {
            this.browser = browser;
            this.args = args;
            this.deferral = deferral;
            Url = url;
            Method = method;
            Headers = headers;
        }

        public override void Complete(ResourceResponse response) {
            if (Interlocked.Exchange(ref completed, 1) != 0) {
                return;
            }

            // read the content in the caller thread, it can be slow
            byte[] content = Array.Empty<byte>();
            try {
                if (response != null) {
                    content = response.ReadContent();
                }
            } catch (Exception e) {
                browser.ReportError(e);
                response = null;
            }

            browser.RunOnUIThread(() => browser.SendResponse(args, deferral, Url, response, content), () => deferral.Complete());
        }
    }

    /// <summary>
    /// <see cref="INativeBrowser"/> implemented with WebView2 (the Chromium based, evergreen, web view of Windows).
    /// Only the <c>Microsoft.Web.WebView2.Core</c> api is used: the web view is hosted in a child window (HWND) of the avalonia window.
    /// </summary>
    internal sealed class WinBrowser : INativeBrowser {

        private static readonly string[] Schemes = { ResourceUrl.EmbeddedScheme, ResourceUrl.CustomScheme, ResourceUrl.LocalScheme };

        // The environment (the browser process and its user data folder) is shared by all the web views.
        private static Task<CoreWebView2Environment> environmentTask;
        private static IntPtr parkingWindow;

        private readonly INativeBrowserOwner owner;
        private readonly HashSet<string> authenticationAttempts = new HashSet<string>();

        private CoreWebView2Environment environment;
        private CoreWebView2Controller controller;
        private CoreWebView2 core;
        private bool isCreating;
        private bool isInitialized;
        private bool disposed;

        // The window that avalonia hosts. The web view lives in it while the host has a size, otherwise (not hosted, or the host is still empty)
        // it is "parked" in an invisible window and keeps the size it was preloaded with: the page has to be rendered to report the size of its content,
        // and the windows that host the views wait for that size before they are shown.
        private IntPtr hostWindow;
        private bool isHostAttached;
        private double hostWidth;
        private double hostHeight;
        private double scaling = 1.0;
        private int preloadWidth = 800;
        private int preloadHeight = 600;

        private bool allowDeveloperTools;
        private double zoomFactor = 1.0;
        private bool isLoading;
        private bool isBackForwardNavigation;
        private string lastTitle;

        public WinBrowser(INativeBrowserOwner owner) {
            this.owner = owner;
        }

        public bool IsCreated => isInitialized;

        public bool IsWebSecurityDisabled { get; set; }

        // ---- creation ------------------------------------------------------------------------------------------------

        public void Create(int width, int height) {
            if (isCreating || isInitialized || disposed) {
                return;
            }
            isCreating = true;

            preloadWidth = Math.Max(1, width);
            preloadHeight = Math.Max(1, height);

            EnsureParkingWindow();
            CreateAsync();
        }

        private async void CreateAsync() {
            try {
                environmentTask ??= CreateEnvironmentAsync(IsWebSecurityDisabled);
                environment = await environmentTask;
                if (disposed) {
                    return;
                }

                controller = await environment.CreateCoreWebView2ControllerAsync(parkingWindow);
                if (disposed) {
                    controller.Close();
                    controller = null;
                    return;
                }

                core = controller.CoreWebView2;
                await InitializeAsync();
                if (disposed) {
                    return;
                }

                isInitialized = true;
                UpdateWebViewParent();
                owner.OnBrowserInitialized();
            } catch (Exception e) {
                isCreating = false;
                ReportError(e is WebView2RuntimeNotFoundException
                    ? new InvalidOperationException("The WebView2 runtime is not installed. Install the Evergreen WebView2 Runtime (https://developer.microsoft.com/microsoft-edge/webview2).", e)
                    : e);
            }
        }

        private static Task<CoreWebView2Environment> CreateEnvironmentAsync(bool disableWebSecurity) {
            var settings = WebView.Settings;

            var options = new CoreWebView2EnvironmentOptions {
                AdditionalBrowserArguments = BuildBrowserArguments(settings, disableWebSecurity)
            };

            // the schemes have to be registered so they behave like http(s) (authority, secure context, cors)
            foreach (var scheme in Schemes) {
                var registration = new CoreWebView2CustomSchemeRegistration(scheme) {
                    TreatAsSecure = true,
                    HasAuthorityComponent = true
                };
                registration.AllowedOrigins.Add("*");
                options.CustomSchemeRegistrations.Add(registration);
            }

            string userDataFolder;
            if (settings.PersistCache) {
                var appName = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "WebViewControl";
                userDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebViewControl", appName);
            } else {
                userDataFolder = settings.CachePath;
                // the cache is discarded when the process ends
                AppDomain.CurrentDomain.ProcessExit += (_, __) => TryDeleteFolder(userDataFolder);
            }

            return CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder, options);
        }

        private static string BuildBrowserArguments(GlobalSettings settings, bool disableWebSecurity) {
            // the views are created before they are hosted (preload), the native occlusion calculation would consider them hidden
            var disabledFeatures = new List<string> { "CalculateNativeWinOcclusion" };
            var arguments = new List<string>();

            if (disableWebSecurity) {
                // same as the cef based web view with IsSecurityDisabled
                arguments.Add("--disable-web-security");
            }
            if (settings.EnableVideoAutoplay) {
                arguments.Add("--autoplay-policy=no-user-gesture-required");
            }

            foreach (var item in settings.CommandLineSwitches) {
                var name = item.Key.StartsWith("-") ? item.Key : "--" + item.Key;
                if (name == "--disable-features") {
                    disabledFeatures.AddRange(item.Value.Split(','));
                } else {
                    arguments.Add(string.IsNullOrEmpty(item.Value) ? name : $"{name}={item.Value}");
                }
            }

            arguments.Add("--disable-features=" + string.Join(",", disabledFeatures));
            return string.Join(" ", arguments);
        }

        private static void TryDeleteFolder(string folder) {
            try {
                if (Directory.Exists(folder)) {
                    Directory.Delete(folder, recursive: true);
                }
            } catch {
                // the browser process may still be releasing files, nothing else to do
            }
        }

        private async Task InitializeAsync() {
            var settings = WebView.Settings;
            var coreSettings = core.Settings;

            coreSettings.AreDevToolsEnabled = allowDeveloperTools;
            coreSettings.AreDefaultScriptDialogsEnabled = false; // handled in ScriptDialogOpening
            coreSettings.AreBrowserAcceleratorKeysEnabled = false; // reload, print, find, zoom... are not for the pages of the application
            coreSettings.IsStatusBarEnabled = false;
            coreSettings.IsZoomControlEnabled = false;
            coreSettings.IsSwipeNavigationEnabled = false;
            coreSettings.IsPinchZoomEnabled = false;
            coreSettings.IsPasswordAutosaveEnabled = false;
            coreSettings.IsGeneralAutofillEnabled = false;
            if (!string.IsNullOrEmpty(settings.UserAgent)) {
                coreSettings.UserAgent = settings.UserAgent;
            }

            var color = settings.BackgroundColor;
            controller.DefaultBackgroundColor = Color.FromArgb(255, color.R, color.G, color.B);
            controller.AllowExternalDrop = false; // dropping a file would navigate away from the application
            controller.ShouldDetectMonitorScaleChanges = false; // the scale is the one of the avalonia host
            controller.ZoomFactor = zoomFactor;

            foreach (var scheme in Schemes) {
                core.AddWebResourceRequestedFilter(scheme + "://*", CoreWebView2WebResourceContext.All);
            }

            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.ContentLoading += OnContentLoading;
            core.NavigationCompleted += OnNavigationCompleted;
            core.DocumentTitleChanged += OnDocumentTitleChanged;
            core.NewWindowRequested += OnNewWindowRequested;
            core.ProcessFailed += OnProcessFailed;
            core.WebMessageReceived += OnWebMessageReceived;
            core.ScriptDialogOpening += OnScriptDialogOpening;
            core.BasicAuthenticationRequested += OnBasicAuthenticationRequested;
            core.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
            controller.MoveFocusRequested += OnMoveFocusRequested;

            // the bridge runs before any script of the page (it only does something in the top frame)
            await core.AddScriptToExecuteOnDocumentCreatedAsync(NativeBridgeScript.Source);
        }

        // ---- hosting -------------------------------------------------------------------------------------------------

        private static void EnsureParkingWindow() {
            if (parkingWindow != IntPtr.Zero && Win32.IsWindow(parkingWindow)) {
                return;
            }

            // a visible (not minimized) top level window, far outside of the screen: the web views kept in it render normally, the user never sees it
            parkingWindow = Win32.CreateWindowEx(Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE, "Static", "WebViewControl parking window",
                                                 Win32.WS_POPUP | Win32.WS_CLIPCHILDREN, -32000, -32000, 1920, 1200, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (parkingWindow == IntPtr.Zero) {
                throw new InvalidOperationException("Could not create the window that hosts the web views until they are attached");
            }
            Win32.ShowWindow(parkingWindow, Win32.SW_SHOWNOACTIVATE);
        }

        public (IntPtr handle, string descriptor) CreateHostHandle(IntPtr parent) {
            Create(800, 600);

            if (hostWindow == IntPtr.Zero || !Win32.IsWindow(hostWindow)) {
                hostWindow = Win32.CreateWindowEx(0, "Static", string.Empty, Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_CLIPCHILDREN | Win32.WS_CLIPSIBLINGS,
                                                  0, 0, 1, 1, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (hostWindow == IntPtr.Zero) {
                    throw new InvalidOperationException("Could not create the window that hosts the web view");
                }
            }

            isHostAttached = true;
            UpdateWebViewParent();
            return (hostWindow, "HWND");
        }

        public void OnHostBoundsChanged(double width, double height, double scaling) {
            hostWidth = width;
            hostHeight = height;
            this.scaling = scaling > 0 ? scaling : 1.0;
            UpdateWebViewParent();
        }

        public void OnHostDetached() {
            isHostAttached = false;
            if (!disposed) {
                // the host window is destroyed with its parent: the web view must leave it first
                UpdateWebViewParent();
                if (hostWindow != IntPtr.Zero) {
                    Win32.DestroyWindow(hostWindow);
                    hostWindow = IntPtr.Zero;
                }
            }
        }

        private bool HostHasSize => hostWidth >= 1 && hostHeight >= 1;

        /// <summary>
        /// The web view is inside the avalonia host while the host has a size, and has the size of the host. Otherwise it is parked
        /// and keeps the size it was preloaded with (see the comment of <see cref="hostWindow"/>).
        /// </summary>
        private void UpdateWebViewParent() {
            if (controller == null || core == null) {
                return;
            }

            if (isHostAttached && HostHasSize && hostWindow != IntPtr.Zero) {
                if (controller.ParentWindow != hostWindow) {
                    controller.ParentWindow = hostWindow;
                }
                controller.RasterizationScale = scaling;
                controller.Bounds = new Rectangle(0, 0, (int)Math.Round(hostWidth * scaling), (int)Math.Round(hostHeight * scaling));
            } else {
                if (controller.ParentWindow != parkingWindow) {
                    controller.ParentWindow = parkingWindow;
                }
                controller.RasterizationScale = 1.0;
                controller.Bounds = new Rectangle(0, 0, preloadWidth, preloadHeight);
            }
            controller.IsVisible = true;
        }

        // ---- state ---------------------------------------------------------------------------------------------------

        public string Address => core?.Source;

        public string Title => core?.DocumentTitle;

        public bool CanGoBack => core != null && core.CanGoBack;

        public bool CanGoForward => core != null && core.CanGoForward;

        public bool IsLoading => isLoading;

        public double ZoomFactor {
            get => controller?.ZoomFactor ?? zoomFactor;
            set {
                zoomFactor = value;
                if (controller != null) {
                    controller.ZoomFactor = value;
                }
            }
        }

        public bool AreDeveloperToolsAllowed {
            get => allowDeveloperTools;
            set {
                allowDeveloperTools = value;
                if (core != null) {
                    core.Settings.AreDevToolsEnabled = value;
                }
            }
        }

        // ---- navigation ----------------------------------------------------------------------------------------------

        public void LoadUrl(string url) {
            if (core == null) {
                return;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out _)) {
                throw new ArgumentException($"Invalid url: {url}", nameof(url));
            }
            core.Navigate(url);
        }

        public void Reload(bool ignoreCache) {
            if (core == null) {
                return;
            }
            if (ignoreCache) {
                CallProtocol("Page.reload", "{\"ignoreCache\":true}");
            } else {
                core.Reload();
            }
        }

        public void GoBack() {
            if (core != null && core.CanGoBack) {
                isBackForwardNavigation = true;
                core.GoBack();
            }
        }

        public void GoForward() {
            if (core != null && core.CanGoForward) {
                isBackForwardNavigation = true;
                core.GoForward();
            }
        }

        public void RunScript(string script) {
            if (core == null || disposed) {
                return;
            }
            // results (and errors) are reported through the bridge
            core.ExecuteScriptAsync(script).ContinueWith(t => ReportError(t.Exception), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private void CallProtocol(string method, string parametersJson) {
            core.CallDevToolsProtocolMethodAsync(method, parametersJson).ContinueWith(t => ReportError(t.Exception), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        // ---- developer tools -----------------------------------------------------------------------------------------

        public void ShowDeveloperTools() {
            AreDeveloperToolsAllowed = true;
            core?.OpenDevToolsWindow();
        }

        public void CloseDeveloperTools() {
            // WebView2 has no api to close the developer tools window, it is closed by the user
        }

        // ---- focus and edit commands ---------------------------------------------------------------------------------

        public void Focus() {
            controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }

        public void Cut() => PerformEditCommand("cut");

        public void Copy() => PerformEditCommand("copy");

        public void Paste() => PerformEditCommand("paste");

        public void SelectAll() => PerformEditCommand("selectAll");

        private void PerformEditCommand(string command) {
            if (core == null) {
                return;
            }
            // the editing commands of the browser (execCommand is not allowed to paste)
            CallProtocol("Input.dispatchKeyEvent", $"{{\"type\":\"rawKeyDown\",\"commands\":[\"{command}\"]}}");
        }

        // ---- events from WebView2 (UI thread) ------------------------------------------------------------------------

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
            Guard(() => {
                var message = e.TryGetWebMessageAsString();
                if (message != null) {
                    owner.OnScriptMessage(message);
                }
            });
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e) {
            Guard(() => {
                authenticationAttempts.Clear();
                var isBackForward = isBackForwardNavigation;
                isBackForwardNavigation = false;

                if (owner.OnNavigating(e.Uri, "GET", isMainFrame: true, isBackForward)) {
                    e.Cancel = true;
                    return;
                }
                isLoading = true;
            });
        }

        private void OnFrameNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e) {
            Guard(() => {
                if (owner.OnNavigating(e.Uri, "GET", isMainFrame: false, isBackForward: false)) {
                    e.Cancel = true;
                }
            });
        }

        private void OnContentLoading(object sender, CoreWebView2ContentLoadingEventArgs e) {
            Guard(() => {
                owner.OnAddressChanged(Address);
                owner.OnNavigationCommitted(Address);
            });
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e) {
            Guard(() => {
                isLoading = false;
                if (e.IsSuccess) {
                    NotifyTitle();
                    owner.OnNavigationFinished(Address);
                } else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) { // canceled: a new navigation started, or the navigation was cancelled by the owner
                    owner.OnNavigationFailed(Address, (int)e.WebErrorStatus, e.WebErrorStatus.ToString());
                }
            });
        }

        private void OnDocumentTitleChanged(object sender, object e) {
            Guard(NotifyTitle);
        }

        private void NotifyTitle() {
            var title = Title;
            if (title != lastTitle) {
                lastTitle = title;
                owner.OnTitleChanged(title);
            }
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e) {
            e.Handled = true; // never opens a window of the browser
            Guard(() => owner.OnPopupRequested(e.Uri));
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e) {
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) {
                Guard(owner.OnProcessTerminated);
            }
        }

        private void OnScriptDialogOpening(object sender, CoreWebView2ScriptDialogOpeningEventArgs e) {
            var deferral = e.GetDeferral();
            Guard(() => {
                var kind = e.Kind == CoreWebView2ScriptDialogKind.Prompt ? JavascriptDialogKind.Prompt :
                           e.Kind == CoreWebView2ScriptDialogKind.Confirm ? JavascriptDialogKind.Confirm : JavascriptDialogKind.Alert;

                var handled = owner.OnJavascriptDialog(kind, e.Message, e.DefaultText, (accepted, text) => {
                    if (accepted) {
                        e.ResultText = text ?? string.Empty;
                        e.Accept();
                    }
                    deferral.Complete();
                });

                if (!handled) {
                    deferral.Complete(); // dismissed
                }
            });
        }

        private void OnBasicAuthenticationRequested(object sender, CoreWebView2BasicAuthenticationRequestedEventArgs e) {
            Guard(() => {
                var uri = new Uri(e.Uri);
                var key = $"{uri.Host}:{uri.Port}:{e.Challenge}";

                // do not insist when the provided credentials were already rejected, it would loop forever
                if (!authenticationAttempts.Add(key)) {
                    e.Cancel = true;
                    return;
                }

                NativeTrace.Write($"authentication requested by {uri.Host}:{uri.Port}");
                if (owner.OnAuthenticationRequested(false, uri.Host, uri.Port, e.Challenge, out var userName, out var password)) {
                    e.Response.UserName = userName ?? string.Empty;
                    e.Response.Password = password ?? string.Empty;
                } else {
                    e.Cancel = true;
                }
            });
        }

        private void OnServerCertificateErrorDetected(object sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e) {
            Guard(() => {
                var host = new Uri(e.RequestUri).Host;
                e.Action = owner.OnCertificateError(host) ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow : CoreWebView2ServerCertificateErrorAction.Default;
            });
        }

        private void OnMoveFocusRequested(object sender, CoreWebView2MoveFocusRequestedEventArgs e) {
            // tab navigation reached the end of the page, give the focus back to the avalonia window
            e.Handled = true;
            Guard(() => {
                if (hostWindow != IntPtr.Zero) {
                    var root = Win32.GetAncestor(hostWindow, Win32.GA_ROOT);
                    if (root != IntPtr.Zero) {
                        Win32.SetFocus(root);
                    }
                }
            });
        }

        // ---- resources -----------------------------------------------------------------------------------------------

        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e) {
            var request = e.Request;
            var url = request.Uri;
            var method = request.Method ?? "GET";

            var headers = new NameValueCollection();
            foreach (var header in request.Headers) {
                headers[header.Key] = header.Value;
            }

            var deferral = e.GetDeferral();
            Guard(() => {
                var resourceRequest = new WinResourceRequest(this, e, deferral, url, method, headers);

                NativeTrace.Write($"resource requested: {method} {url}");

                if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)) {
                    // cors preflight, there is nothing to ask the owner
                    resourceRequest.Complete(new ResourceResponse { StatusCode = 204 });
                    return;
                }

                owner.OnResourceRequested(resourceRequest);
            }, () => deferral.Complete());
        }

        internal void SendResponse(CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2Deferral deferral, string url, ResourceResponse response, byte[] content) {
            try {
                var status = response?.StatusCode ?? 404;
                var headers = NativeResponseHeaders.Build(response, status, content.Length);

                var headersText = new StringBuilder();
                foreach (var key in headers.AllKeys) {
                    headersText.Append(key).Append(": ").Append(headers[key]).Append("\r\n");
                }

                NativeTrace.Write($"resource response: {status} {headers["Content-Type"]} {content.Length} bytes {url}");

                var stream = content.Length > 0 ? new MemoryStream(content) : null;
                args.Response = environment.CreateWebResourceResponse(stream, status, ((HttpStatusCode)status).ToString(), headersText.ToString());
            } catch (Exception e) {
                ReportError(e);
            } finally {
                deferral.Complete();
            }
        }

        // ---- helpers -------------------------------------------------------------------------------------------------

        /// <param name="onSkipped">Called (in the calling thread) when the action will never run because the browser was disposed</param>
        internal void RunOnUIThread(Action action, Action onSkipped = null) {
            if (disposed) {
                onSkipped?.Invoke();
                return;
            }
            if (UIThread.CheckAccess()) {
                Guard(action);
            } else {
                UIThread.Post(() => {
                    if (!disposed) {
                        Guard(action);
                    } else {
                        onSkipped?.Invoke();
                    }
                });
            }
        }

        /// <summary>
        /// The handlers of WebView2 must not throw, forward the exceptions to the owner instead.
        /// </summary>
        private void Guard(Action action, Action onError = null) {
            try {
                action();
            } catch (Exception e) {
                ReportError(e);
                onError?.Invoke();
            }
        }

        internal void ReportError(Exception e) {
            if (e == null) {
                return;
            }
            try {
                owner.OnError(e);
            } catch {
                // nothing else to do
            }
        }

        public void Dispose() {
            if (disposed) {
                return;
            }
            disposed = true;
            isInitialized = false;

            if (core != null) {
                core.WebResourceRequested -= OnWebResourceRequested;
                core.NavigationStarting -= OnNavigationStarting;
                core.FrameNavigationStarting -= OnFrameNavigationStarting;
                core.ContentLoading -= OnContentLoading;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.DocumentTitleChanged -= OnDocumentTitleChanged;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.ProcessFailed -= OnProcessFailed;
                core.WebMessageReceived -= OnWebMessageReceived;
                core.ScriptDialogOpening -= OnScriptDialogOpening;
                core.BasicAuthenticationRequested -= OnBasicAuthenticationRequested;
                core.ServerCertificateErrorDetected -= OnServerCertificateErrorDetected;
                core.Stop();
                core = null;
            }

            if (controller != null) {
                controller.MoveFocusRequested -= OnMoveFocusRequested;
                controller.Close();
                controller = null;
            }

            if (hostWindow != IntPtr.Zero) {
                Win32.DestroyWindow(hostWindow);
                hostWindow = IntPtr.Zero;
            }
        }
    }
}
