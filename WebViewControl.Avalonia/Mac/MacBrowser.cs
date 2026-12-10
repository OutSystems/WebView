using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Threading;
using Avalonia.Threading;
using static WebViewControl.Native.Mac.Objc;

namespace WebViewControl.Native.Mac {

    /// <summary>
    /// Completes a request received by the WKURLSchemeHandler.
    /// </summary>
    internal sealed class MacResourceRequest : ResourceRequest {

        private readonly MacBrowser browser;

        public MacResourceRequest(MacBrowser browser, IntPtr task, string url, string method, NameValueCollection headers) {
            this.browser = browser;
            Task = task;
            Url = url;
            Method = method;
            Headers = headers;
            ResourceType = ToResourceType(headers?["Sec-Fetch-Dest"]);
        }

        // WKURLSchemeTask does not say what the resource is: the fetch metadata that WebKit adds to the request is used when it is there
        // (otherwise the type is unknown)
        internal static ResourceType ToResourceType(string fetchDestination) {
            switch ((fetchDestination ?? string.Empty).ToLowerInvariant()) {
                case "style":
                    return ResourceType.Stylesheet;
                case "script":
                    return ResourceType.Script;
                case "image":
                    return ResourceType.Image;
                case "font":
                    return ResourceType.FontResource;
                case "empty":
                    return ResourceType.Xhr;
                case "serviceworker":
                    return ResourceType.ServiceWorker;
                default:
                    return ResourceType.Unknown;
            }
        }

        /// <summary>
        /// The (retained) WKURLSchemeTask.
        /// </summary>
        public IntPtr Task { get; }

        /// <summary>
        /// Set (in the UI thread) when WebKit cancelled the task, from then on no message can be sent to it.
        /// </summary>
        public bool Stopped { get; set; }

        protected override void Send(ResourceResponse response, byte[] content) => browser.SendSchemeTaskResponse(this, response, content);

        protected override void ReportError(Exception exception) => browser.ReportError(exception);

        protected override void RunOnUIThread(Action action) => browser.RunOnUIThread(action);
    }

    internal sealed class MacBrowser : INativeBrowser {

        private const string BridgeHandlerName = "rvBridge";

        private static IntPtr sharedNonPersistentDataStore;

        private readonly INativeBrowserOwner owner;
        private readonly Dictionary<IntPtr, MacResourceRequest> activeTasks = new Dictionary<IntPtr, MacResourceRequest>();

        private IntPtr bridge;
        private IntPtr userContentController;
        private IntPtr webView;

        // The view that avalonia hosts. The web view is inside it, so its size is not tied to the size of the host:
        // WebKit does not render a view with an empty frame, and the host is empty until the page reports the size of its content.
        private IntPtr hostView;
        private int preloadWidth = 800;
        private int preloadHeight = 600;
        private double hostWidth;
        private double hostHeight;
        private bool isHostAttached;
        private bool disposed;
        private bool allowDeveloperTools;
        private string lastTitle;

        static MacBrowser() {
            if (NativeTrace.Enabled) {
                // the windows of the application, every 4 seconds
                DispatcherTimer.Run(() => {
                    TraceWindows("periodic");
                    return true;
                }, TimeSpan.FromSeconds(4));
            }
        }

        public MacBrowser(INativeBrowserOwner owner) {
            this.owner = owner;
        }

        public bool IsCreated => webView != IntPtr.Zero;

        // a WKURLSchemeHandler has no public way to answer a redirect
        public bool FollowsSchemeRedirects => false;

        /// <summary>
        /// The version of the WebKit framework that the web views use, like "WebKit 20621.2.5.11.8 (macOS 26.0)". WKWebView has no public version:
        /// it is the one of the framework, which is updated with the OS (and Safari), so the version of macOS is added.
        /// </summary>
        internal static string GetRuntimeVersion() {
            // WebKit is not loaded in the process unless it is loaded
            dlopen("/System/Library/Frameworks/WebKit.framework/WebKit", 2 /* RTLD_NOW */);
            var webViewClass = Cls("WKWebView");
            if (webViewClass == IntPtr.Zero) {
                return "WebKit not available";
            }
            var info = Send(Send(Cls("NSBundle"), Sel("bundleForClass:"), webViewClass), Sel("infoDictionary"));
            string Read(string key) => info == IntPtr.Zero ? null : FromNSString(Send(info, Sel("objectForKey:"), NSString(key)));
            var build = Read("CFBundleVersion");
            var shortVersion = Read("CFBundleShortVersionString");
            var version = string.IsNullOrEmpty(build) ? shortVersion : build;
            return $"WebKit {(string.IsNullOrEmpty(version) ? "unknown" : version)} (macOS {Environment.OSVersion.Version})";
        }

        // ---- creation ------------------------------------------------------------------------------------------------

        public void Create(int width, int height) {
            if (webView != IntPtr.Zero || disposed) {
                return;
            }

            var settings = WebView.Settings;

            preloadWidth = Math.Max(1, width);
            preloadHeight = Math.Max(1, height);

            bridge = MacBridgeClass.CreateInstance(this);

            var configuration = New("WKWebViewConfiguration");
            try {
                Send(configuration, Sel("setWebsiteDataStore:"), GetDataStore(settings.PersistCache));

                foreach (var scheme in new[] { ResourceUrl.EmbeddedScheme, ResourceUrl.CustomScheme, ResourceUrl.LocalScheme }) {
                    Send(configuration, Sel("setURLSchemeHandler:forURLScheme:"), bridge, NSString(scheme));
                }

                if (settings.EnableVideoAutoplay) {
                    Send(configuration, Sel("setMediaTypesRequiringUserActionForPlayback:"), 0L); // WKAudiovisualMediaTypeNone
                }

                userContentController = Retain(Send(configuration, Sel("userContentController")));
                Send(userContentController, Sel("addScriptMessageHandler:name:"), bridge, NSString(BridgeHandlerName));

                // WKUserScriptInjectionTimeAtDocumentStart = 0, in every frame like in WebView2: the drag and drop fixes of NativeBridge.js are
                // needed in the frames of the page (the bridge itself only runs in the top frame, and the messages of the other frames are ignored)
                var userScript = Send(Send(Cls("WKUserScript"), Sel("alloc")), Sel("initWithSource:injectionTime:forMainFrameOnly:"), NSString(NativeBridgeScript.Source), 0L, (byte)0);
                Send(userContentController, Sel("addUserScript:"), userScript);
                Release(userScript);

                // reports the "accept" of the file inputs, in every frame (the content of a page can be an iframe)
                var acceptScript = Send(Send(Cls("WKUserScript"), Sel("alloc")), Sel("initWithSource:injectionTime:forMainFrameOnly:"), NSString(FileAcceptFilter.Script), 0L, (byte)0);
                Send(userContentController, Sel("addUserScript:"), acceptScript);
                Release(acceptScript);

                // the web view works on a copy of the configuration, the preferences have to be set before it is created
                var preferences = Send(configuration, Sel("preferences"));
                SetDeveloperExtras(preferences, allowDeveloperTools);
                // window.open is reported to the owner (PopupOpening) also when a script calls it without a user gesture, as WebView2 does: by default
                // WebKit drops it without asking the UI delegate. No window is ever created (see MacBridgeClass.CreateWebView).
                Send(preferences, Sel("setJavaScriptCanOpenWindowsAutomatically:"), (byte)1);
                if (IsWebSecurityDisabled && RespondsTo(preferences, "_setWebSecurityEnabled:")) {
                    // IsSecurityDisabled: the same origin policy is off for this view
                    Send(preferences, Sel("_setWebSecurityEnabled:"), (byte)0);
                }

                webView = MacWebViewClass.CreateInstance(this, new CGRect(0, 0, width, height), configuration);
            } finally {
                Release(configuration); // the web view keeps its own copy
            }

            Send(webView, Sel("setNavigationDelegate:"), bridge);
            Send(webView, Sel("setUIDelegate:"), bridge);

            // the title and the url also change without a navigation (document.title, history.pushState): they are observed
            foreach (var keyPath in ObservedKeyPaths) {
                Send(webView, Sel("addObserver:forKeyPath:options:context:"), bridge, NSString(keyPath), NSKeyValueObservingOptionNew, IntPtr.Zero);
            }

            if (!string.IsNullOrEmpty(settings.UserAgent)) {
                Send(webView, Sel("setCustomUserAgent:"), NSString(settings.UserAgent));
            }

            var color = settings.BackgroundColor;
            if (NativeBackground.IsCustom(color) && RespondsTo(webView, "setUnderPageBackgroundColor:")) {
                var nsColor = Send(Cls("NSColor"), Sel("colorWithSRGBRed:green:blue:alpha:"), color.R / 255.0, color.G / 255.0, color.B / 255.0, 1.0);
                Send(webView, Sel("setUnderPageBackgroundColor:"), nsColor);
            }

            // Until the page paints its first frame (a view that was just created, a document that is loading) WKWebView fills itself with white,
            // which flashes in a dark theme. With a background color other than white the view does not draw its own background: what is behind
            // it (the dark window that hosts it) shows instead. The page paints over it as soon as it has content.
            if (NativeBackground.IsCustom(color)) {
                if (RespondsTo(webView, "_setDrawsBackground:")) {
                    Send(webView, Sel("_setDrawsBackground:"), (byte)0);
                } else {
                    NativeTrace.Write("the web view does not support _setDrawsBackground: it can flash white before the first paint");
                }
            }

            ApplyInspectable(allowDeveloperTools);

            // the view is created before it is hosted (preload)
            UpdateWebViewParent();

            // notify asynchronously, like the other browser events
            Dispatcher.UIThread.Post(() => {
                if (!disposed) {
                    Guard(owner.OnBrowserInitialized);
                }
            });
        }

        public void OnHostDetached() {
            isHostAttached = false;
            if (!disposed) {
                UpdateWebViewParent();
            }
        }

        // ---- parking ------------------------------------------------------------------------------------------------

        private static IntPtr parkingWindow;

        /// <summary>
        /// WebKit only renders the pages of the views that are visible: a view that is not in a window is "hidden", so requestAnimationFrame never runs,
        /// the timers are throttled and the ResizeObserver notifications are not delivered. The views are created before they are hosted (preload) and
        /// the windows that host them wait for the page to report its layout (the size of the dialogs, of the tooltips) before being shown,
        /// so a view that is not hosted yet is kept in an invisible window.
        /// The window is tiny, transparent, ignores the mouse and floats above the normal windows (otherwise the other windows would occlude it).
        /// </summary>
        private void Park() {
            var parkingContent = parkingWindow == IntPtr.Zero ? IntPtr.Zero : Send(parkingWindow, Sel("contentView"));
            if (parkingContent != IntPtr.Zero && Send(webView, Sel("superview")) == parkingContent) {
                return; // already parked
            }

            if (parkingWindow == IntPtr.Zero) {
                var screen = Send(Cls("NSScreen"), Sel("mainScreen"));
                var screenFrame = screen == IntPtr.Zero ? new CGRect(0, 0, 100, 100) : SendRect(screen, Sel("frame"));

                var window = Send(Send(Cls("NSWindow"), Sel("alloc")), Sel("initWithContentRect:styleMask:backing:defer:"),
                                  new CGRect(screenFrame.X + screenFrame.Width / 2, screenFrame.Y + screenFrame.Height / 2, 1, 1), 0L /* borderless */, 2L /* buffered */, (byte)0);
                Send(window, Sel("setReleasedWhenClosed:"), (byte)0);
                Send(window, Sel("setOpaque:"), (byte)0);
                Send(window, Sel("setBackgroundColor:"), Send(Cls("NSColor"), Sel("clearColor")));
                Send(window, Sel("setHasShadow:"), (byte)0);
                Send(window, Sel("setIgnoresMouseEvents:"), (byte)1);
                Send(window, Sel("setExcludedFromWindowsMenu:"), (byte)1);
                Send(window, Sel("setAlphaValue:"), 0.0);
                Send(window, Sel("setLevel:"), 3L); // NSFloatingWindowLevel
                Send(window, Sel("setCollectionBehavior:"), 1L | 8L | 16L | 64L); // all spaces, transient, stationary, ignored by the windows cycle
                Send(window, Sel("orderFrontRegardless"));
                parkingWindow = window;
            }

            NativeTrace.Write("parking the web view in the invisible window, so it keeps rendering until it is hosted");
            Send(Send(parkingWindow, Sel("contentView")), Sel("addSubview:"), webView);
        }

        public void OnHostBoundsChanged(double width, double height, double scaling) {
            hostWidth = width;
            hostHeight = height;
            UpdateWebViewParent();
            if (NativeTrace.Enabled && webView != IntPtr.Zero) {
                NativeTrace.Write($"host bounds {width:0.#}x{height:0.#}; web view frame={SendRect(webView, Sel("frame"))} window={DescribeWindow(Send(webView, Sel("window")))}");
            }
        }

        private static string DescribeWindow(IntPtr window) {
            if (window == IntPtr.Zero) {
                return "none";
            }
            var title = FromNSString(Send(window, Sel("title")));
            var cls = FromNSString(Send(Send(window, Sel("class")), Sel("description")));
            return $"'{title}' {cls} visible={SendBool(window, Sel("isVisible"))} key={SendBool(window, Sel("isKeyWindow"))} frame={SendRect(window, Sel("frame"))}";
        }

        /// <summary>
        /// Trace only: logs the windows of the application.
        /// </summary>
        internal static void TraceWindows(string reason) {
            var windows = Send(Send(Cls("NSApplication"), Sel("sharedApplication")), Sel("windows"));
            var count = SendLong(windows, Sel("count"));
            NativeTrace.Write($"windows ({reason}): {count}");
            for (long i = 0; i < count; i++) {
                var window = Send(windows, Sel("objectAtIndex:"), (IntPtr)i);
                NativeTrace.Write("   " + DescribeWindow(window));
                if (SendBool(window, Sel("isVisible")) != 0) {
                    TraceViews(Send(window, Sel("contentView")), 1);
                }
            }
        }

        private static void TraceViews(IntPtr view, int depth) {
            if (view == IntPtr.Zero || depth > 6) {
                return;
            }
            var cls = FromNSString(Send(Send(view, Sel("class")), Sel("description")));
            var extra = cls == "WKWebView" ? $" url={FromNSUrl(Send(view, Sel("URL")))} loading={SendBool(view, Sel("isLoading"))}" : "";
            NativeTrace.Write($"   {new string(' ', depth * 2)}{cls} frame={SendRect(view, Sel("frame"))} hidden={SendBool(view, Sel("isHidden"))}{extra}");
            var subviews = Send(view, Sel("subviews"));
            var count = SendLong(subviews, Sel("count"));
            for (long i = 0; i < count; i++) {
                TraceViews(Send(subviews, Sel("objectAtIndex:"), (IntPtr)i), depth + 1);
            }
        }

        public (IntPtr handle, string descriptor) CreateHostHandle(IntPtr parent) {
            Create(800, 600);
            NativeTrace.Write($"attaching native view to host view (window={DescribeWindow(Send(parent, Sel("window")))})");

            if (hostView == IntPtr.Zero) {
                hostView = New("NSView");
            }
            ApplyHostBackground();
            isHostAttached = true;
            UpdateWebViewParent();
            return (hostView, "NSView");
        }

        private System.Drawing.Color? hostBackground;

        public void SetHostBackgroundColor(System.Drawing.Color color) {
            hostBackground = color;
            ApplyHostBackground();
        }

        /// <summary>
        /// Paints the host view with the color found around it, which is what shows through a web view that does not draw its own background
        /// (see <see cref="NativeBackground"/>) until the page has painted: the same as the background of the host window in WebView2.
        /// </summary>
        private void ApplyHostBackground() {
            if (hostView == IntPtr.Zero || hostBackground is not { } color) {
                return;
            }
            Send(hostView, Sel("setWantsLayer:"), (byte)1);
            var nsColor = Send(Cls("NSColor"), Sel("colorWithSRGBRed:green:blue:alpha:"), color.R / 255.0, color.G / 255.0, color.B / 255.0, 1.0);
            Send(Send(hostView, Sel("layer")), Sel("setBackgroundColor:"), Send(nsColor, Sel("CGColor")));
        }

        private bool HostHasSize => hostWidth >= 1 && hostHeight >= 1;

        /// <summary>
        /// The web view is inside the avalonia host while the host has a size, and has the size of the host. Otherwise (not hosted, or the host is
        /// still empty) it is parked and keeps the size of its host, or the size it was preloaded with when it was never hosted.
        /// Avalonia hides the native views of the hosts that are empty, and WebKit does not render a view that is hidden or has an empty frame.
        /// But the host is empty until the page reports the size of its content, which it can only do if it is rendered: so while the host is empty
        /// the page is laid out, rendered and can report the size of its content as if it was hosted.
        /// </summary>
        private void UpdateWebViewParent() {
            if (webView == IntPtr.Zero) {
                return;
            }

            if (isHostAttached && HostHasSize) {
                if (Send(webView, Sel("superview")) != hostView) {
                    Send(hostView, Sel("addSubview:"), webView); // also takes it from the parking window
                }
                Send(webView, Sel("setFrame:"), new CGRect(0, 0, hostWidth, hostHeight));
            } else {
                Park();
                // a view that was hosted keeps the size of its host while it is parked (its tab is not the selected one): the page is not laid
                // out again, with the preload size and then with the host size, every time the tab is selected. Before it was hosted the
                // preload size is the best guess of the size it will have.
                var parkedWidth = HostHasSize ? hostWidth : preloadWidth;
                var parkedHeight = HostHasSize ? hostHeight : preloadHeight;
                Send(webView, Sel("setFrame:"), new CGRect(0, 0, parkedWidth, parkedHeight));
            }
        }

        private static IntPtr GetDataStore(bool persist) {
            if (persist) {
                return Send(Cls("WKWebsiteDataStore"), Sel("defaultDataStore"));
            }
            // shared by all the web views, so the local storage is shared between views that use the same domain
            if (sharedNonPersistentDataStore == IntPtr.Zero) {
                sharedNonPersistentDataStore = Retain(Send(Cls("WKWebsiteDataStore"), Sel("nonPersistentDataStore")));
            }
            return sharedNonPersistentDataStore;
        }

        // ---- state ---------------------------------------------------------------------------------------------------

        public string Address => webView == IntPtr.Zero ? null : FromNSUrl(Send(webView, Sel("URL")));

        public string Title => webView == IntPtr.Zero ? null : FromNSString(Send(webView, Sel("title")));

        public bool CanGoBack => webView != IntPtr.Zero && SendBool(webView, Sel("canGoBack")) != 0;

        public bool CanGoForward => webView != IntPtr.Zero && SendBool(webView, Sel("canGoForward")) != 0;

        public bool IsLoading => webView != IntPtr.Zero && SendBool(webView, Sel("isLoading")) != 0;

        public double ZoomFactor {
            get => webView == IntPtr.Zero || !RespondsTo(webView, "pageZoom") ? 1.0 : SendDouble(webView, Sel("pageZoom"));
            set {
                if (webView != IntPtr.Zero && RespondsTo(webView, "setPageZoom:")) {
                    Send(webView, Sel("setPageZoom:"), value);
                }
            }
        }

        public bool IsWebSecurityDisabled { get; set; }

        public bool AreDeveloperToolsAllowed {
            get => allowDeveloperTools;
            set {
                allowDeveloperTools = value;
                ApplyInspectable(value);
            }
        }

        private void ApplyInspectable(bool inspectable) {
            if (webView == IntPtr.Zero) {
                return;
            }

            var flag = (byte)(inspectable ? 1 : 0);

            // WKWebView.isInspectable (macOS 13.3+) allows attaching the Safari web inspector (Develop menu)
            if (RespondsTo(webView, "setInspectable:")) {
                Send(webView, Sel("setInspectable:"), flag);
            }

            SetDeveloperExtras(Send(Send(webView, Sel("configuration")), Sel("preferences")), inspectable);
        }

        /// <summary>
        /// The local inspector (context menu "Inspect Element", <see cref="ShowDeveloperTools"/>) is gated by a (private) preference.
        /// </summary>
        private static void SetDeveloperExtras(IntPtr preferences, bool enabled) {
            if (RespondsTo(preferences, "_setDeveloperExtrasEnabled:")) {
                Send(preferences, Sel("_setDeveloperExtrasEnabled:"), (byte)(enabled ? 1 : 0));
            }
        }

        // ---- navigation ----------------------------------------------------------------------------------------------

        public void LoadUrl(string url) {
            if (webView == IntPtr.Zero) {
                return;
            }
            var nsUrl = NSUrl(url);
            if (nsUrl == IntPtr.Zero) {
                throw new ArgumentException($"Invalid url: {url}", nameof(url));
            }
            Send(webView, Sel("loadRequest:"), Send(Cls("NSURLRequest"), Sel("requestWithURL:"), nsUrl));
        }

        public void Reload(bool ignoreCache) {
            if (webView != IntPtr.Zero) {
                Send(webView, Sel(ignoreCache ? "reloadFromOrigin" : "reload"));
            }
        }

        public void GoBack() {
            if (webView != IntPtr.Zero) {
                Send(webView, Sel("goBack"));
            }
        }

        public void GoForward() {
            if (webView != IntPtr.Zero) {
                Send(webView, Sel("goForward"));
            }
        }

        public void RunScript(string script, Action<string> onError = null) {
            if (webView != IntPtr.Zero && !disposed) {
                // results (and errors thrown while the script runs) are reported through the bridge. The completion handler is only
                // needed to learn about a script that could not be parsed
                var handler = onError == null ? IntPtr.Zero : ScriptCompletion.Create(onError);
                Send(webView, Sel("evaluateJavaScript:completionHandler:"), NSString(script), handler);
            }
        }

        // ---- developer tools -----------------------------------------------------------------------------------------

        public void ShowDeveloperTools() {
            AreDeveloperToolsAllowed = true;

            // there is no public api to open the inspector, use the (private) one when available.
            // Otherwise the inspector is available through Safari's Develop menu.
            var inspector = GetInspector();
            if (inspector == IntPtr.Zero || !RespondsTo(inspector, "show")) {
                return;
            }

            Send(inspector, Sel("show"));
            DetachInspectorWhenVisible(attemptsLeft: 50);
        }

        private IntPtr GetInspector() {
            if (webView == IntPtr.Zero || !RespondsTo(webView, "_inspector")) {
                return IntPtr.Zero;
            }
            return Send(webView, Sel("_inspector"));
        }

        /// <summary>
        /// By default WebKit attaches the inspector inside the view hierarchy of the web view (it adds a sibling view and shrinks the page),
        /// which conflicts with the layout of the native control host. So, as soon as the inspector is visible, it is detached into its own window.
        /// </summary>
        private void DetachInspectorWhenVisible(int attemptsLeft) {
            DispatcherTimer.RunOnce(() => {
                var inspector = disposed ? IntPtr.Zero : GetInspector();
                if (inspector == IntPtr.Zero) {
                    return;
                }
                if (SendBool(inspector, Sel("isVisible")) != 0) {
                    if (RespondsTo(inspector, "detach")) {
                        Send(inspector, Sel("detach"));
                    }
                } else if (attemptsLeft > 0) {
                    DetachInspectorWhenVisible(attemptsLeft - 1);
                }
            }, TimeSpan.FromMilliseconds(100));
        }

        public void CloseDeveloperTools() {
            var inspector = GetInspector();
            if (inspector != IntPtr.Zero && RespondsTo(inspector, "close")) {
                Send(inspector, Sel("close"));
            }
        }

        // ---- focus and edit commands ---------------------------------------------------------------------------------

        public void Focus() {
            if (webView == IntPtr.Zero) {
                return;
            }
            var window = Send(webView, Sel("window"));
            if (window != IntPtr.Zero) {
                Send(window, Sel("makeFirstResponder:"), webView);
            }
        }

        public void Cut() => PerformAction("cut:", "cut");

        public void Copy() => PerformAction("copy:", "copy");

        public void Paste() => PerformAction("paste:", "paste");

        public void SelectAll() => PerformAction("selectAll:", "selectAll");

        // the responder chain of the web view reaches the focused frame; without those actions the page is asked to do it (in every frame, see the edit command relay of NativeBridge.js)
        public void Undo() => PerformAction("undo:", "undo");

        public void Redo() => PerformAction("redo:", "redo");

        public void Delete() => PerformAction("delete:", "delete");

        private void PerformAction(string selector, string editCommand) {
            if (webView == IntPtr.Zero) {
                return;
            }
            if (RespondsTo(webView, selector)) {
                Send(webView, Sel(selector), IntPtr.Zero);
            } else {
                // the command runs in the frame that has the focus (the content of a page can be an iframe): the main frame hands it down
                RunScript($"window.__rvFrameFlags && window.__rvFrameFlags.execCommand('{editCommand}')");
            }
        }

        // ---- callbacks from the bridge class (UI thread) -------------------------------------------------------------

        /// <summary>
        /// The accept filter of the file input that was clicked last, used by the file panel that WebKit asks for right after.
        /// </summary>
        internal FileAcceptFilter LastFileAcceptFilter { get; private set; } = FileAcceptFilter.Parse(null);

        /// <summary>
        /// Gives the accept filter that was reported for the panel that is about to be shown, and forgets it: each panel is preceded by
        /// its own report, so a panel that has none (an input that could not be seen) is not limited by the filter of an earlier one.
        /// </summary>
        internal FileAcceptFilter TakeLastFileAcceptFilter() {
            var filter = LastFileAcceptFilter;
            LastFileAcceptFilter = FileAcceptFilter.Parse(null);
            return filter;
        }

        internal void OnScriptMessage(string json, bool isMainFrame) {
            if (json == null) {
                return;
            }
            // the message is read once: only a message of that type is the report of an input (any frame can send it), the others go on
            if (FileAcceptFilter.TryReadMessage(json, out var acceptFilter)) {
                LastFileAcceptFilter = acceptFilter;
                return;
            }
            // only the top frame is bridged (NativeBridge.js enforces it on the page side, which a frame can skip): the messages
            // of any other frame must not reach the registered objects
            if (!isMainFrame) {
                NativeTrace.Write("ignored a message from a frame that is not the main frame");
                return;
            }
            owner.OnScriptMessage(json);
        }

        internal bool FileDialogsDisabled => owner.FileDialogsDisabled;

        internal void OnExternalDragEntered(string[] filePaths, string text) => owner.OnExternalDragEntered(filePaths, text);

        internal bool OnNavigationRequested(string url, string method, bool isMainFrame, bool isBackForward) => owner.OnNavigating(url, method, isMainFrame, isBackForward);

        internal void OnNavigationCommitted() {
            NotifyAddress();
            owner.OnNavigationCommitted(Address);
        }

        internal void OnNavigationFinished() {
            NotifyTitle();
            owner.OnNavigationFinished(Address);
        }

        private const string TitleKeyPath = "title";
        private const string UrlKeyPath = "URL";
        private const string LoadingKeyPath = "loading";
        private static readonly string[] ObservedKeyPaths = { TitleKeyPath, UrlKeyPath, LoadingKeyPath };
        private const long NSKeyValueObservingOptionNew = 1;

        private string lastAddress;

        internal void OnObservedValueChanged(string keyPath) {
            if (disposed) {
                return;
            }
            if (keyPath == TitleKeyPath) {
                NotifyTitle();
            } else if (keyPath == UrlKeyPath || keyPath == LoadingKeyPath) {
                // WKWebView shows the url of a navigation as soon as it starts, before it is even decided (BeforeNavigate), and puts the previous one
                // back when it fails or is cancelled: while it loads, the url is not the one of the document. A navigation reports its url when it
                // commits; a url changed by the document itself (history.pushState) is reported now, or once the load ends.
                if (!IsLoading) {
                    NotifyAddress();
                }
            }
        }

        private void NotifyTitle() {
            var title = Title;
            if (title != lastTitle) {
                lastTitle = title;
                owner.OnTitleChanged(title);
            }
        }

        private void NotifyAddress() {
            var address = Address;
            if (address != lastAddress) {
                lastAddress = address;
                owner.OnAddressChanged(address);
            }
        }

        internal void OnNavigationFailed(int errorCode, string description, string url) {
            const int NSURLErrorCancelled = -999;
            if (errorCode == NSURLErrorCancelled) {
                return; // aborted, for instance because a new navigation started
            }
            owner.OnNavigationFailed(url ?? Address, errorCode, description);
        }

        // WKWebView does not say why the web content process ended (not even the exit code)
        internal void OnContentProcessTerminated() => owner.OnProcessTerminated(ProcessTerminationReason.Crashed, "WKWebView webViewWebContentProcessDidTerminate (the reason is not reported by WebKit)");

        internal bool IsDisposed => disposed;

        /// <returns>The NSURLSessionAuthChallengeDisposition and the (autoreleased) NSURLCredential to use</returns>
        internal (long disposition, IntPtr credential) OnAuthenticationChallenge(IntPtr challenge) {
            const long UseCredential = 0;            // NSURLSessionAuthChallengeUseCredential
            const long PerformDefaultHandling = 1;   // NSURLSessionAuthChallengePerformDefaultHandling
            const long PersistenceForSession = 1;    // NSURLCredentialPersistenceForSession

            var protectionSpace = Send(challenge, Sel("protectionSpace"));
            var method = FromNSString(Send(protectionSpace, Sel("authenticationMethod")));
            var host = FromNSString(Send(protectionSpace, Sel("host")));

            switch (method) {
                case "NSURLAuthenticationMethodServerTrust":
                    if (owner.OnCertificateError(host)) {
                        return (UseCredential, Send(Cls("NSURLCredential"), Sel("credentialForTrust:"), Send(protectionSpace, Sel("serverTrust"))));
                    }
                    return (PerformDefaultHandling, IntPtr.Zero);

                case "NSURLAuthenticationMethodClientCertificate":
                    return (PerformDefaultHandling, IntPtr.Zero);
            }

            // basic, digest, ntlm, negotiate... for the server or for a proxy.
            // Do not insist when the provided credentials were already rejected, it would loop forever.
            if (SendLong(challenge, Sel("previousFailureCount")) > 0) {
                return (PerformDefaultHandling, IntPtr.Zero);
            }

            var isProxy = SendBool(protectionSpace, Sel("isProxy")) != 0;
            var port = (int)SendLong(protectionSpace, Sel("port"));
            var realm = FromNSString(Send(protectionSpace, Sel("realm")));
            NativeTrace.Write($"authentication requested ({method}, proxy={isProxy}) by {host}:{port}");

            if (!owner.OnAuthenticationRequested(isProxy, host, port, realm, out var userName, out var password)) {
                return (PerformDefaultHandling, IntPtr.Zero);
            }

            var credential = Send(Cls("NSURLCredential"), Sel("credentialWithUser:password:persistence:"), NSString(userName ?? string.Empty), NSString(password ?? string.Empty), PersistenceForSession);
            return (UseCredential, credential);
        }

        internal bool OnPopupRequested(string url) => owner.OnPopupRequested(url);

        internal bool OnJavascriptDialog(JavascriptDialogKind kind, string message, string defaultValue, Action<bool, string> complete) =>
            owner.OnJavascriptDialog(kind, message, defaultValue, complete);

        internal void OnSchemeTaskStarted(IntPtr task) {
            var request = Send(task, Sel("request"));
            var url = FromNSUrl(Send(request, Sel("URL")));
            var method = FromNSString(Send(request, Sel("HTTPMethod"))) ?? "GET";
            var headers = FromNSDictionary(Send(request, Sel("allHTTPHeaderFields")));

            var resourceRequest = new MacResourceRequest(this, Retain(task), url, method, headers);
            activeTasks[task] = resourceRequest;

            NativeTrace.Write($"resource requested: {method} {url}");

            if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)) {
                // cors preflight, there is nothing to ask the owner
                resourceRequest.Complete(new ResourceResponse { StatusCode = 204 });
                return;
            }

            owner.OnResourceRequested(resourceRequest);
        }

        internal void OnSchemeTaskStopped(IntPtr task) {
            if (activeTasks.TryGetValue(task, out var request)) {
                NativeTrace.Write($"resource request cancelled by the page: {request.Url}");
                activeTasks.Remove(task);
                request.Stopped = true;
                Release(request.Task);
            }
        }

        // ---- scheme task responses (UI thread) ----------------------------------------------------------------------

        internal void SendSchemeTaskResponse(MacResourceRequest request, ResourceResponse response, byte[] content) {
            if (request.Stopped || !activeTasks.Remove(request.Task)) {
                return; // cancelled by WebKit (or the browser was disposed), nothing can be sent anymore
            }

            var task = request.Task;
            try {
                var status = response?.StatusCode ?? 404;
                var headers = NativeResponseHeaders.Build(response, status, content.Length, request.Headers?["Origin"]);

                NativeTrace.Write($"resource response: {status} {headers["Content-Type"]} {content.Length} bytes {request.Url}");

                var url = Send(Send(task, Sel("request")), Sel("URL"));
                var nsResponse = Send(Send(Cls("NSHTTPURLResponse"), Sel("alloc")), Sel("initWithURL:statusCode:HTTPVersion:headerFields:"),
                                      url, (long)status, NSString("HTTP/1.1"), ToNSDictionary(headers));
                try {
                    Send(task, Sel("didReceiveResponse:"), nsResponse);
                    if (content.Length > 0) {
                        Send(task, Sel("didReceiveData:"), NSData(content));
                    }
                    Send(task, Sel("didFinish"));
                } finally {
                    Release(nsResponse);
                }
            } finally {
                Release(task);
            }
        }

        // ---- helpers -------------------------------------------------------------------------------------------------

        /// <param name="onSkipped">Called when the action will never run because the browser was disposed</param>
        internal void RunOnUIThread(Action action, Action onSkipped = null) {
            if (disposed) {
                // what is skipped is still done where the action would have run (WebKit expects its handlers to be called in the main thread)
                if (onSkipped != null) {
                    if (Dispatcher.UIThread.CheckAccess()) {
                        Guard(onSkipped);
                    } else {
                        Dispatcher.UIThread.Post(() => Guard(onSkipped));
                    }
                }
                return;
            }
            if (Dispatcher.UIThread.CheckAccess()) {
                Guard(action);
            } else {
                Dispatcher.UIThread.Post(() => {
                    if (!disposed) {
                        Guard(action);
                    } else if (onSkipped != null) {
                        Guard(onSkipped);
                    }
                });
            }
        }

        /// <summary>
        /// Exceptions cannot cross the objective-c boundary, forward them to the owner instead.
        /// </summary>
        internal void Guard(Action action) {
            try {
                action();
            } catch (Exception e) {
                ReportError(e);
            }
        }

        internal void ReportError(Exception e) {
            try {
                owner.OnError(e);
            } catch {
                // nothing else to do
            }
        }

        // the JavaScript dialogs that the owner holds without having answered: dismissed when the view is disposed
        private readonly List<Action> openDialogs = new List<Action>();

        internal void TrackDialog(Action dismiss) {
            lock (openDialogs) {
                openDialogs.Add(dismiss);
            }
        }

        internal void UntrackDialog(Action dismiss) {
            lock (openDialogs) {
                openDialogs.Remove(dismiss);
            }
        }

        public void Dispose() {
            if (disposed) {
                return;
            }
            disposed = true;

            Action[] dialogs;
            lock (openDialogs) {
                dialogs = openDialogs.ToArray();
                openDialogs.Clear();
            }
            foreach (var dismiss in dialogs) {
                Guard(dismiss);
            }

            if (webView != IntPtr.Zero) {
                // an observer that is not removed before the web view is released crashes the process
                foreach (var keyPath in ObservedKeyPaths) {
                    Send(webView, Sel("removeObserver:forKeyPath:"), bridge, NSString(keyPath));
                }
                Send(webView, Sel("stopLoading"));
                Send(webView, Sel("setNavigationDelegate:"), IntPtr.Zero);
                Send(webView, Sel("setUIDelegate:"), IntPtr.Zero);
                Send(userContentController, Sel("removeScriptMessageHandlerForName:"), NSString(BridgeHandlerName));
                Send(userContentController, Sel("removeAllUserScripts"));
                Send(webView, Sel("removeFromSuperview"));
                if (hostView != IntPtr.Zero) {
                    Send(hostView, Sel("removeFromSuperview"));
                    Release(hostView);
                    hostView = IntPtr.Zero;
                }
                Release(userContentController);
                MacWebViewClass.Forget(webView);
                Release(webView);
                webView = IntPtr.Zero;
                userContentController = IntPtr.Zero;
            }

            foreach (var request in activeTasks.Values) {
                request.Stopped = true;
                Release(request.Task);
            }
            activeTasks.Clear();

            if (bridge != IntPtr.Zero) {
                MacBridgeClass.DestroyInstance(bridge);
                bridge = IntPtr.Zero;
            }
        }
    }
}
