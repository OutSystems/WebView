#pragma warning disable CS0067 // events kept for API compatibility but not raised yet

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using WebViewControl.Native;

namespace WebViewControl {

    public partial class WebView : BaseControl, IDisposable, INativeBrowserOwner {

        private const string MainFrameName = null;

        private object SyncRoot { get; } = new object();

        private INativeBrowser browser;

        /// <summary>
        /// The native web view (used by the tests).
        /// </summary>
        internal INativeBrowser NativeBrowser => browser;
        private NativeBrowserHost host;
        private bool isDeveloperToolsOpened;
        private Action pendingInitialization;
        private string htmlToLoad;
        private volatile bool isDisposing;
        private bool isKeyboardInputDisabled;

        private CountdownEvent JavascriptPendingCalls { get; } = new CountdownEvent(1);

        private CancellationTokenSource AsyncCancellationTokenSource { get; } = new CancellationTokenSource();

        /// <summary>
        /// Raised when the native web view is ready. On Windows it is raised again when the web view is created again, after its browser process ended.
        /// </summary>
        public event Action WebViewInitialized;

        /// <summary>
        /// NOTE: This event is raised in the UI thread, inside the decision about the navigation: what it does delays the navigation, and a script that waits for the page started from it does not complete until it returns.
        /// </summary>
        public event BeforeNavigateEventHandler BeforeNavigate;

        /// <summary>
        /// NOTE: This event is not executed on the UI thread. Do not use Dipatcher.Invoke (use BeginInvoke) while in the context of this event otherwise it may lead to a dead-lock.
        /// </summary>
        public event BeforeResourceLoadEventHandler BeforeResourceLoad;

        public event NavigatedEventHandler Navigated;
        public event LoadFailedEventHandler LoadFailed;
        public event ResourceLoadFailedEventHandler ResourceLoadFailed;

        // NOTE: downloads are not supported by the native web views yet, the events are kept for API compatibility
        [Obsolete("Downloads are not supported by the native web views: this event is never raised")]
        public event DownloadProgressChangedEventHandler DownloadProgressChanged;
        [Obsolete("Downloads are not supported by the native web views: this event is never raised")]
        public event DownloadStatusChangedEventHandler DownloadCompleted;
        [Obsolete("Downloads are not supported by the native web views: this event is never raised")]
        public event DownloadStatusChangedEventHandler DownloadCancelled;

        public event JavascriptContextCreatedEventHandler JavascriptContextCreated;
        public event Action TitleChanged;
        public event UnhandledAsyncExceptionEventHandler UnhandledAsyncException;
        public event Action</*url*/string> PopupOpening;

        internal event Action Disposed;
        internal event JavascriptContextReleasedEventHandler JavascriptContextReleased;
        internal event JavacriptDialogShowEventHandler JavacriptDialogShown;

        // Raised when files or text coming from outside of the web view are dragged over it. On macOS the full paths of the files are known
        // when the drag enters. On Windows (WebView2) the paths are only known when the files are dropped: the array that is reported when
        // the drag enters has an empty entry per file, and the paths are filled in when they are dropped. The dragged text is only reported on macOS.
        internal event FilesDraggingEventHandler FilesDragging;
        internal event TextDraggingEventHandler TextDragging;

        private static int domainId = 1;

        // the web view keeps the same zoom level for all the pages under the same domain
        // having different domains will prevent synced zoom
        private string CurrentDomainId { get; }

        private string DefaultLocalUrl { get; }

        /// <summary>
        /// Executed when a web view is initialized. Can be used to attach or configure the webview before it's ready.
        /// </summary>
        public static event Action<WebView> GlobalWebViewInitialized;

        public static GlobalSettings Settings { get; } = new GlobalSettings();

        private static readonly Lazy<string> nativeRuntimeVersion = new Lazy<string>(NativeBrowserFactory.GetRuntimeVersion);

        /// <summary>
        /// The version of the web view runtime of the OS that renders the pages: the WebView2 runtime on Windows ("WebView2 runtime 131.0.2903.86"),
        /// the WebKit framework on macOS ("WebKit 20621.2.5.11.8 (macOS 26.0)"). For diagnostic reports, to tell whether an issue depends on it.
        /// It does not need a web view to exist, and never throws: when it cannot be read the text says so.
        /// </summary>
        public static string NativeRuntimeVersion => nativeRuntimeVersion.Value;

        public WebView() : this(false) { }

        /// <param name="useSharedDomain">Shared domains means that the webview default domain will always be the same. When <paramref ref="useSharedDomain"/> is false a
        /// unique domain is used for every webview.</param>
        internal WebView(bool useSharedDomain) {
            if (useSharedDomain) {
                CurrentDomainId = string.Empty;
            } else {
                CurrentDomainId = Interlocked.Increment(ref domainId).ToString();
            }

            DefaultLocalUrl = UrlHelper.DefaultLocalUrl.WithDomain(CurrentDomainId);

            Initialize();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Initialize() {
            // a designer shows the control without running it: no native web view and no UI thread to capture
            DetectDesignMode(ref isInDesignMode);
            if (!isInDesignMode) {
                // from now on the global settings cannot be changed
                Settings.IsLoaded = true;
                UIThread.Capture();
            }

            browser = NativeBrowserFactory.Create(this);
            host = new NativeBrowserHost(this, browser);
            EditCommands = new EditCommands(this);

            ExtraInitialize();

            GlobalWebViewInitialized?.Invoke(this);
        }

        partial void ExtraInitialize();

        private bool isInDesignMode;

        /// <summary>
        /// Lets the web view of the UI framework say that it is shown by a designer (the WPF one has it), where the native web view is not created.
        /// </summary>
        partial void DetectDesignMode(ref bool isDesignMode);

        ~WebView() {
            InnerDispose();
        }

        public void Dispose() {
            InnerDispose();
            GC.SuppressFinalize(this);
        }

        private void InnerDispose() {
            lock (SyncRoot) {
                if (isDisposing) {
                    return;
                }
                isDisposing = true;
            }

            var disposed = false;

            void InternalDispose() {
                if (disposed) {
                    return; // bail-out
                }

                disposed = true;

                AsyncCancellationTokenSource.Cancel();

                WebViewInitialized = null;
                BeforeNavigate = null;
                BeforeResourceLoad = null;
                Navigated = null;
                LoadFailed = null;
#pragma warning disable CS0618 // the events that are not raised are released like the others
                DownloadProgressChanged = null;
                DownloadCompleted = null;
                DownloadCancelled = null;
#pragma warning restore CS0618
                JavascriptContextCreated = null;
                TitleChanged = null;
                UnhandledAsyncException = null;
                JavascriptContextReleased = null;

                // complete whatever is waiting for the page before releasing the browser
                AbortPendingScripts();

                AsyncCancellationTokenSource.Dispose();

                // the native objects can only be released in the UI thread (the finalizer thread is not)
                // (there is none when the construction failed before it was created: the finalizer still runs for the partially built object)
                var nativeBrowser = browser;
                if (nativeBrowser != null) {
                    RunInUI(() => nativeBrowser.Dispose());
                }

                Disposed?.Invoke();
            }

            // A pending call can be waiting for a script evaluation (a registered method that awaits EvaluateScript): once the disposal
            // started the results of the scripts are not processed anymore, so complete them now or the pending call (and so the wait
            // below) would never end.
            AbortPendingScripts();

            if (JavascriptPendingCalls.CurrentCount > 1) {
                // avoid dead-lock, wait for all pending calls to finish
                Task.Run(() => {
                    JavascriptPendingCalls.Signal(); // remove dummy entry
                    JavascriptPendingCalls.Wait();
                    InternalDispose();
                });
                return;
            }

            InternalDispose();
        }

        internal bool IsDisposing => isDisposing;

        private volatile bool allowDeveloperTools;

        public bool AllowDeveloperTools {
            get => allowDeveloperTools;
            set {
                allowDeveloperTools = value;
                RunInUI(() => browser.AreDeveloperToolsAllowed = value);
                ApplyDocumentSettings();
            }
        }

        private string InternalAddress {
            get => UIThread.CheckAccess() ? browser.Address : cachedAddress;
            set {
                if (InternalAddress != value) {
                    LoadUrl(value, MainFrameName);
                }
            }
        }

        public EditCommands EditCommands { get; private set; }

        public bool CanGoBack => UIThread.CheckAccess() ? browser.CanGoBack : cachedCanGoBack;

        public bool CanGoForward => UIThread.CheckAccess() ? browser.CanGoForward : cachedCanGoForward;

        public void GoBack() => RunInUI(() => browser.GoBack());

        public void GoForward() => RunInUI(() => browser.GoForward());

        /// <summary>
        /// On Windows the http(s) fonts and stylesheets of other origins are served with a CORS header (the same origin policy of the browser stays on).
        /// On macOS it has no effect: the same origin policy is never turned off, because a frame of another origin could then call the registered objects.
        /// </summary>
        public bool IsSecurityDisabled {
            get => browser.IsWebSecurityDisabled;
            set => browser.IsWebSecurityDisabled = value;
        }

        /// <summary>
        /// Whether the invalid certificates are accepted. WebView2 reads it when the view is created: set it before the view is.
        /// </summary>
        public bool IgnoreCertificateErrors { get; set; }

        public bool IsHistoryDisabled { get; set; }

        public TimeSpan? DefaultScriptsExecutionTimeout { get; set; }

        private bool disableBuiltinContextMenus;

        public bool DisableBuiltinContextMenus {
            get => disableBuiltinContextMenus;
            set {
                disableBuiltinContextMenus = value;
                ApplyDocumentSettings();
            }
        }

        private bool disableFileDialogs;

        public bool DisableFileDialogs {
            get => disableFileDialogs;
            set {
                disableFileDialogs = value;
                // enforced by the browser where the engine allows it (the script of the page is only a second barrier: the page can change it)
                RunInUI(() => browser?.SetFileDialogsDisabled(value));
                ApplyDocumentSettings();
            }
        }

        bool INativeBrowserOwner.FileDialogsDisabled => disableFileDialogs;

        public bool IsBrowserInitialized => browser.IsCreated;

        public bool IsJavascriptEngineInitialized => contextReady;

        public ProxyAuthentication ProxyAuthentication { get; set; }

        public bool IgnoreMissingResources { get; set; }

        public string Title => UIThread.CheckAccess() ? browser.Title : cachedTitle;

        /// <summary>
        /// When enabled the keyboard events are not delivered to the page.
        /// </summary>
        public bool IsKeyboardInputDisabled {
            get => isKeyboardInputDisabled;
            set {
                isKeyboardInputDisabled = value;
                ApplyDocumentSettings();
            }
        }

        private double zoomPercentage = 1;

        public double ZoomPercentage {
            get => zoomPercentage; // the zoom is only changed through this property
            set {
                zoomPercentage = value;
                ExecuteWhenInitialized(() => browser.ZoomFactor = value);
            }
        }

        public void ShowDeveloperTools() {
            ExecuteWhenInitialized(() => {
                browser.ShowDeveloperTools();
                AllowDeveloperTools = true; // opening them allows them (also the key of the page)
                isDeveloperToolsOpened = true;
            });
        }

        public void CloseDeveloperTools() {
            if (isDeveloperToolsOpened) {
                RunInUI(() => browser.CloseDeveloperTools());
                isDeveloperToolsOpened = false;
            }
        }

        private void ToggleDeveloperTools() {
            if (isDeveloperToolsOpened) {
                CloseDeveloperTools();
            } else {
                ShowDeveloperTools();
            }
        }

        public void LoadUrl(string address, string frameName = MainFrameName) {
            if (!this.IsMainFrame(frameName)) {
                throw new NotSupportedException("Loading urls in frames other than the main frame is not supported by the native web view");
            }

            if (address != DefaultLocalUrl) {
                htmlToLoad = null;
            }
            ExecuteWhenInitialized(() => browser.LoadUrl(address));
        }

        public void LoadResource(ResourceUrl resourceUrl, string frameName = MainFrameName) {
            LoadUrl(resourceUrl.WithDomain(CurrentDomainId), frameName);
        }

        public void LoadHtml(string html) {
            htmlToLoad = html;
            LoadUrl(DefaultLocalUrl, MainFrameName);
        }

        public void Reload(bool ignoreCache = false) {
            RunInUI(() => {
                if (!IsBrowserInitialized) {
                    // a web view that is being created again (its browser process ended) reloads its page once it is created; otherwise there is nothing to reload
                    browser.Reload(ignoreCache);
                } else if (!browser.IsLoading) {
                    browser.Reload(ignoreCache);
                }
            });
        }

        /// <summary>
        /// Creates the native web view ahead of time, with an initial size (used through InternalsVisibleTo by libraries that preload their views).
        /// </summary>
        internal void InitializeBrowser(int initialWidth, int initialHeight) {
            EnsureBrowserCreated(initialWidth, initialHeight);
        }

        /// <summary>
        /// Creates the underlying native web view, if it was not created yet. The native view is created when the control is
        /// attached to a window, preloading can be used to create it before that happens.
        /// </summary>
        internal void EnsureBrowserCreated(int width, int height) {
            if (isDisposing || browser.IsCreated) {
                return;
            }

            try {
                browser.Create(width, height);
            } catch (Exception e) {
                // the scripts that wait for the view must not wait forever
                FailPendingWork(e);
                throw;
            }

            if (browser.IsCreated) {
                RunPendingInitialization();
            }
        }

        private void RunPendingInitialization() {
            if (isDisposing) {
                return; // the queued actions (a navigation, the zoom...) are for a view that is not wanted anymore
            }

            Action pending;
            lock (SyncRoot) {
                pending = pendingInitialization;
                pendingInitialization = null;
            }
            if (pending != null) {
                // one by one: an action that fails (a navigation to an invalid address...) must not keep the ones queued after it from running
                foreach (Action action in pending.GetInvocationList()) {
                    if (isDisposing) {
                        break; // an action (or the handler of its error) disposed the view
                    }
                    ExecuteWithAsyncErrorHandling(action);
                }
            }
        }

        void INativeBrowserOwner.OnBrowserInitialized() {
            // a creation that succeeds after a failed one (the runtime was installed meanwhile) is a fresh start
            ClearCreationFailure();
            // when the creation is asynchronous, this is when what was waiting for the browser can run
            RunPendingInitialization();
            AsyncExecuteInUI(() => WebViewInitialized?.Invoke());
        }

        private void ExecuteWhenInitialized(Action action) {
            void Run() {
                if (isDisposing) {
                    return;
                }
                if (browser.IsCreated) {
                    action();
                    return;
                }
                lock (SyncRoot) {
                    pendingInitialization += action;
                }
            }

            if (UIThread.CheckAccess()) {
                Run();
            } else {
                // posted to the UI thread: the caller is not there to receive the exceptions of the action (an invalid url, for instance)
                UIThread.Post(() => ExecuteWithAsyncErrorHandling(Run));
            }
        }

        [DebuggerNonUserCode]
        private void ExecuteWithAsyncErrorHandling(Action action) => ExecuteWithAsyncErrorHandlingOnFrame(action, null);

        [DebuggerNonUserCode]
        private void ExecuteWithAsyncErrorHandlingOnFrame(Action action, string frameName) {
            try {
                action();
            } catch (Exception e) {
                ForwardUnhandledAsyncException(e, frameName);
            }
        }

        private void ForwardUnhandledAsyncException(Exception e, string frameName = null) {
            if (isDisposing) {
                return;
            }

            var handled = false;

            var unhandledAsyncException = UnhandledAsyncException;
            if (unhandledAsyncException != null) {
                var eventArgs = new UnhandledAsyncExceptionEventArgs(e, frameName);
                try {
                    unhandledAsyncException(eventArgs);
                    handled = eventArgs.Handled;
                } catch (Exception subscriberException) {
                    // the callers rely on this not throwing (a request that is waiting for an answer, for instance), but the failure of the
                    // handler of the application must not disappear: it is always traced, and thrown in the dispatcher in WPF
                    System.Diagnostics.Trace.TraceError("The UnhandledAsyncException handler threw: " + subscriberException);
                    NativeTrace.Write("the UnhandledAsyncException handler threw: " + subscriberException);
                    ForwardExceptionExtra(ExceptionDispatchInfo.Capture(subscriberException));
                }
            }

            if (!handled) {
                ForwardException(ExceptionDispatchInfo.Capture(e));
            }
        }

        private void ForwardException(ExceptionDispatchInfo exceptionInfo) {
            NativeTrace.Write("unhandled async exception: " + exceptionInfo.SourceException);
            // always visible, not only with WEBVIEW_NATIVE_TRACE: without it a failure like a missing WebView2 runtime leaves a blank view
            // that says nothing when the application does not handle UnhandledAsyncException
            System.Diagnostics.Trace.TraceError("Unhandled exception of the web view: " + exceptionInfo.SourceException);
            ForwardExceptionExtra(exceptionInfo);
        }

        /// <summary>
        /// What the web view of the UI framework does with an exception that no one handled, besides tracing it (the WPF one throws it
        /// in the dispatcher; the Avalonia one does not propagate it).
        /// </summary>
        partial void ForwardExceptionExtra(ExceptionDispatchInfo exceptionInfo);

        // What the native web view reports about its page, as of the last notification (read in the UI thread): the web view itself can only
        // be touched in the UI thread, and the other threads (the methods of the registered objects) read these instead of waiting for it.
        private volatile string cachedAddress;
        private volatile string cachedTitle;
        private volatile bool cachedCanGoBack;
        private volatile bool cachedCanGoForward;

        /// <summary>
        /// Reads the state of the web view, in the UI thread, after a notification of it.
        /// </summary>
        private void RefreshPageState() {
            try {
                cachedAddress = browser.Address;
                cachedTitle = browser.Title;
                cachedCanGoBack = browser.CanGoBack;
                cachedCanGoForward = browser.CanGoForward;
            } catch (Exception e) {
                // a web view that is gone (its process ended) can throw: the previous values stay
                NativeTrace.Write("reading the state of the web view failed: " + e.Message);
            }
        }

        /// <summary>
        /// Runs the action in the UI thread: immediately when already in it, or asynchronously otherwise.
        /// </summary>
        private static void RunInUI(Action action) {
            if (UIThread.CheckAccess()) {
                action();
            } else {
                UIThread.Post(action);
            }
        }

        private void AsyncExecuteInUI(Action action) {
            if (isDisposing) {
                return;
            }
            // use async call to avoid dead-locks, otherwise if the source action tries to to evaluate js it would block
            UIThread.Post(() => {
                if (!isDisposing) {
                    ExecuteWithAsyncErrorHandling(action);
                }
            });
        }

        protected virtual string GetRequestUrl(string url, ResourceType resourceType) => url;

        /// <summary>
        /// Called when the webview has received focus.
        /// </summary>
        protected virtual void OnGotFocus() { }

        /// <summary>
        /// Called when the keyboard navigation (tab) leaves the page, before the focus goes back to the application.
        /// Raised by the WebView2 backend only: WKWebView does not tell when the tab navigation leaves the page.
        /// </summary>
        protected virtual void OnLostFocus() { }

        /// <summary>
        /// Enables or disable support for accessibility tools like screen readers.
        /// The native web views always integrate with the platform's accessibility services.
        /// </summary>
        public void EnableAccessibility(bool enable) { }
    }
}
