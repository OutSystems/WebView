using System;
using System.Collections.Specialized;
using System.IO;

namespace WebViewControl.Native {

    internal enum JavascriptDialogKind {
        Alert,
        Confirm,
        Prompt
    }

    /// <summary>
    /// Response for a resource requested to the web view (through one of the custom schemes).
    /// </summary>
    internal sealed class ResourceResponse {
        public int StatusCode { get; set; } = 200;
        public string MimeType { get; set; }
        public NameValueCollection Headers { get; set; }
        public Stream Content { get; set; }
        public bool AutoDisposeContent { get; set; }

        /// <summary>
        /// Reads the whole content, always from its start: applications can serve the same (seekable) stream instance to several requests
        /// (e.g. cached images), so a stream is always read from the beginning.
        /// Concurrent requests that share a stream are serialized.
        /// </summary>
        public byte[] ReadContent() {
            var stream = Content;
            if (stream == null) {
                return Array.Empty<byte>();
            }

            try {
                lock (stream) {
                    if (stream.CanSeek) {
                        stream.Position = 0;
                    }
                    if (stream is MemoryStream memoryStream) {
                        return memoryStream.ToArray();
                    }
                    using (var buffer = new MemoryStream()) {
                        stream.CopyTo(buffer);
                        return buffer.ToArray();
                    }
                }
            } finally {
                if (AutoDisposeContent) {
                    stream.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// A resource request coming from the native web view. The request must be completed exactly once, from any thread.
    /// </summary>
    internal abstract class ResourceRequest {
        public string Url { get; protected set; }
        public string Method { get; protected set; }
        public NameValueCollection Headers { get; protected set; }

        /// <summary>
        /// What the page is loading (a script, a stylesheet...), when the native web view says it: WebView2 always does, on macOS it is
        /// taken from the fetch metadata of the request when WebKit sends it. Otherwise it is <see cref="ResourceType.Unknown"/>.
        /// </summary>
        public ResourceType ResourceType { get; protected set; }

        private readonly OnceOnly completed = new OnceOnly();

        /// <summary>
        /// Completes the request, once whatever the handler of the application does. A null response completes the request with a 404.
        /// The content is read in the calling thread (it can be slow), and sent in the UI thread.
        /// </summary>
        public void Complete(ResourceResponse response) {
            if (!completed.TryEnter()) {
                return;
            }

            byte[] content = Array.Empty<byte>();
            try {
                if (response != null) {
                    content = response.ReadContent();
                }
            } catch (Exception e) {
                ReportError(e);
                response = null;
            }

            RunOnUIThread(() => Send(response, content));
        }

        /// <summary>
        /// Sends the response to the native web view, in the UI thread. Never called once the browser is disposed.
        /// </summary>
        protected abstract void Send(ResourceResponse response, byte[] content);

        /// <summary>Reports an error to the owner of the browser.</summary>
        protected abstract void ReportError(Exception exception);

        /// <summary>Runs the action in the UI thread, unless the browser is already disposed (the native objects are gone then).</summary>
        protected abstract void RunOnUIThread(Action action);
    }

    /// <summary>
    /// Why the process of a native web view ended.
    /// </summary>
    internal enum ProcessTerminationReason {
        Crashed,
        /// <summary>Terminated from outside (the user or the system ended the process)</summary>
        Killed,
        OutOfMemory
    }

    /// <summary>
    /// Implemented by the <see cref="WebView"/>. The native browser calls it back on the UI thread.
    /// </summary>
    internal interface INativeBrowserOwner {
        /// <returns>True to cancel the navigation</returns>
        bool OnNavigating(string url, string method, bool isMainFrame, bool isBackForward);
        void OnNavigationCommitted(string url);
        void OnNavigationFinished(string url);
        void OnNavigationFailed(string url, int errorCode, string description);
        /// <summary>
        /// Message posted by the page using the native bridge (see NativeBridge.js).
        /// </summary>
        void OnScriptMessage(string json);
        /// <summary>
        /// Something is being dragged from outside of the web view (files of the file manager, or text of another application) over it.
        /// </summary>
        /// <param name="filePaths">Full paths of the dragged files, null when not files. On Windows (WebView2) the paths are not known until the
        /// files are dropped: the entries are empty here, and are filled in when <see cref="OnExternalFilesDropped"/> is called</param>
        /// <param name="text">The dragged text, null when not text (it is only reported on macOS)</param>
        void OnExternalDragEntered(string[] filePaths, string text);
        /// <summary>
        /// The files that were being dragged from outside of the web view were dropped on it, with their full paths.
        /// </summary>
        void OnExternalFilesDropped(string[] filePaths);
        void OnResourceRequested(ResourceRequest request);
        void OnTitleChanged(string title);
        void OnAddressChanged(string url);
        /// <param name="reason">Why the process ended, as far as the native web view knows it</param>
        /// <param name="details">What the native web view says about the failure (the raw reason, the exit code, the frames that were in the process...), to be able to understand it afterwards</param>
        void OnProcessTerminated(ProcessTerminationReason reason, string details);
        /// <returns>True when the popup request was handled</returns>
        bool OnPopupRequested(string url);
        /// <summary>
        /// The keyboard navigation (tab) left the page: the focus goes back to the application.
        /// </summary>
        void OnFocusLeft();
        /// <returns>True when the dialog was handled by the owner (it must call <paramref name="complete"/> later), false to use the default behavior</returns>
        bool OnJavascriptDialog(JavascriptDialogKind kind, string message, string defaultValue, Action<bool, string> complete);
        /// <summary>
        /// When true, the file chooser of the page (a click on an input of type file) must not be shown.
        /// </summary>
        bool FileDialogsDisabled { get; }
        /// <summary>
        /// The native web view was created (and <see cref="INativeBrowser.IsCreated"/> is now true).
        /// </summary>
        void OnBrowserInitialized();
        /// <summary>
        /// The native web view could not be created (asynchronous creation only: when it is synchronous, the failure is thrown to the caller).
        /// What waits for it, like the awaited scripts, has to fail with this error.
        /// </summary>
        void OnBrowserCreationFailed(Exception exception);
        void OnError(Exception exception);

        /// <summary>
        /// The server (or the proxy) requires credentials.
        /// </summary>
        /// <returns>True when credentials are provided</returns>
        bool OnAuthenticationRequested(bool isProxy, string host, int port, string realm, out string userName, out string password);

        /// <returns>True to load the page even though the server certificate is not trusted</returns>
        bool OnCertificateError(string host);
        /// <summary>
        /// Whether the certificate errors are ignored by this view (read when the native web view is created).
        /// </summary>
        bool IgnoreCertificateErrors { get; }
    }

    /// <summary>
    /// Abstraction over the operating system native web view. All members must be called in the UI thread.
    /// </summary>
    internal interface INativeBrowser : IDisposable {

        /// <summary>
        /// True when the native web view is ready to be used.
        /// </summary>
        bool IsCreated { get; }

        /// <summary>
        /// True when the native web view follows a redirect (a 3xx status with a Location header) answered to a request of a custom scheme.
        /// When false, the redirects to http(s) are fetched by the control and served in place of the original url.
        /// </summary>
        bool FollowsSchemeRedirects { get; }

        /// <summary>
        /// Starts creating the underlying native web view, if not created yet. The creation can be asynchronous, in that case
        /// <see cref="INativeBrowserOwner.OnBrowserInitialized"/> is called when it completes.
        /// </summary>
        void Create(int width, int height);

        /// <summary>
        /// Called when the size of the control hosting the native view changes (in device independent units).
        /// </summary>
        void OnHostBoundsChanged(double width, double height, double scaling);

        /// <summary>
        /// Called when the native view stops being hosted by the avalonia control (its window was closed, the view was removed...).
        /// </summary>
        void OnHostDetached();

        /// <summary>
        /// Creates (or returns) the native handle to be hosted by the UI framework's native control host, a child of the <paramref name="parent"/> handle.
        /// The descriptor tells the kind of handle ("NSView", "HWND").
        /// </summary>
        (IntPtr handle, string descriptor) CreateHostHandle(IntPtr parent);

        /// <summary>
        /// The color of what is behind the web view (a background found in the controls around its host). A web view that was just hosted shows
        /// it until it has drawn its first frame. Optional: without it the background color of the global settings is used.
        /// </summary>
        void SetHostBackgroundColor(System.Drawing.Color color) { }

        /// <summary>
        /// Tells the browser that the file dialogs of the pages are disabled (or enabled again). Optional: a browser that is asked by
        /// the engine for each dialog (macOS) reads <see cref="INativeBrowserOwner.FileDialogsDisabled"/> then and needs nothing here.
        /// </summary>
        void SetFileDialogsDisabled(bool disabled) { }

        string Address { get; }
        string Title { get; }
        bool CanGoBack { get; }
        bool CanGoForward { get; }
        bool IsLoading { get; }

        void LoadUrl(string url);
        /// <summary>
        /// Reloads the page. Also called while the web view is not created: a web view that is being created again (its browser process ended)
        /// loads the page it was showing once it is created, the others do nothing.
        /// </summary>
        void Reload(bool ignoreCache);
        void GoBack();
        void GoForward();

        /// <summary>
        /// Runs the script in the main frame without waiting for the result.
        /// </summary>
        /// <param name="script">The script to run.</param>
        /// <param name="onError">Called with the reason when the platform refuses the script (it could not be parsed). Errors thrown while it runs are reported through the bridge instead.</param>
        void RunScript(string script, Action<string> onError = null);

        double ZoomFactor { get; set; }

        bool AreDeveloperToolsAllowed { get; set; }

        /// <summary>
        /// Disables the same origin policy (cross origin requests are not blocked, canvases are not tainted).
        /// Only applied when the native web view is created.
        /// </summary>
        bool IsWebSecurityDisabled { get; set; }
        void ShowDeveloperTools();
        void CloseDeveloperTools();

        void Focus();

        void Cut();
        void Copy();
        void Paste();
        void SelectAll();
        /// <summary>
        /// Undo, redo and delete of the focused editable, in whatever frame it is (unlike a script, which only runs in the main frame).
        /// </summary>
        void Undo();
        void Redo();
        void Delete();
    }
}
