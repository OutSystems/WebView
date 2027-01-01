using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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
        private readonly int creation;

        public WinResourceRequest(WinBrowser browser, CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2Deferral deferral, string url, string method, NameValueCollection headers) : base(browser) {
            this.browser = browser;
            creation = browser.CurrentCreation;
            this.args = args;
            this.deferral = deferral;
            Url = url;
            Method = method;
            Headers = headers;
            ResourceType = ToResourceType(args.ResourceContext);
        }

        private static ResourceType ToResourceType(CoreWebView2WebResourceContext context) {
            switch (context) {
                case CoreWebView2WebResourceContext.Stylesheet:
                    return ResourceType.Stylesheet;
                case CoreWebView2WebResourceContext.Script:
                    return ResourceType.Script;
                case CoreWebView2WebResourceContext.Image:
                    return ResourceType.Image;
                case CoreWebView2WebResourceContext.Font:
                    return ResourceType.FontResource;
                case CoreWebView2WebResourceContext.XmlHttpRequest:
                case CoreWebView2WebResourceContext.Fetch:
                    return ResourceType.Xhr;
                default:
                    return ResourceType.Unknown;
            }
        }

        protected override void Send(ResourceResponse response, byte[] content) {
            if (creation != browser.CurrentCreation) {
                return; // the request belongs to a web view that is gone (its browser process ended): its deferral is dead with it
            }
            if (response == null && browser.TryFetchWithCors(args, deferral, Url, Method, ResourceType, Headers)) {
                return; // not served by the application: fetched with the CORS header (the deferral is completed when done)
            }
            browser.SendResponse(args, deferral, Url, response, content, Headers?["Origin"]);
        }
    }

    /// <summary>
    /// The window class of the window that hosts a web view in the avalonia window. Its background is the background color of the web views: a web view
    /// that was just moved into its host draws nothing for a moment, and an unpainted child of a transparent avalonia window (a popup such as a
    /// tooltip) is shown black.
    /// </summary>
    internal static class HostWindowClass {

        private const string ClassNamePrefix = "WebViewControlHost_";
        private const int ClassAlreadyExists = 1410;

        // a class per color: the background of a class is shared by its windows, and the hosts do not all sit on the same color
        private static readonly Dictionary<int, string> names = new Dictionary<int, string>();

        public static string NameFor(Color color) {
            lock (names) {
                var key = color.ToArgb();
                if (!names.TryGetValue(key, out var name)) {
                    name = Register(color);
                    names[key] = name;
                }
                return name;
            }
        }

        private static string Register(Color color) {
            var className = ClassNamePrefix + (color.R << 16 | color.G << 8 | color.B).ToString("X6");
            var instance = Win32.GetModuleHandle(null);
            var defaultProcedure = NativeLibrary.GetExport(NativeLibrary.Load("user32.dll"), "DefWindowProcW");
            var windowClass = new Win32.WNDCLASSEX {
                cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
                lpfnWndProc = defaultProcedure,
                hInstance = instance,
                hbrBackground = Win32.CreateSolidBrush((uint)(color.R | color.G << 8 | color.B << 16)),
                lpszClassName = className
            };

            if (Win32.RegisterClassEx(ref windowClass) == 0 && Marshal.GetLastWin32Error() != ClassAlreadyExists) {
                return "Static"; // without a background: the system "Static" window class
            }
            return className;
        }
    }

    /// <summary>
    /// <see cref="INativeBrowser"/> implemented with WebView2 (the Chromium based, evergreen, web view of Windows).
    /// Only the <c>Microsoft.Web.WebView2.Core</c> api is used: the web view is hosted in a child window (HWND) of the avalonia window.
    /// </summary>
    internal sealed class WinBrowser : NativeBrowserBase, INativeBrowser {

        private static readonly string[] ExternalSchemes = { Uri.UriSchemeHttp, Uri.UriSchemeHttps };

        private static bool IsExternalUrl(string url) => url != null && ExternalSchemes.Any(scheme => url.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase));

        private static readonly string[] Schemes = { ResourceUrl.EmbeddedScheme, ResourceUrl.CustomScheme, ResourceUrl.LocalScheme };

        // The environment (the browser process and its user data folder) is shared by the web views that need the same browser
        // arguments. Web security is a browser argument that applies to the whole browser process, so the views that disable it get their
        // own environment (and user data folder: WebView2 demands the same options for every environment on a folder).
        // The decision to accept a certificate error is remembered by WebView2 for the host, for every view of the same profile: the views
        // that ignore the certificate errors have their own environment too, so that the decision does not reach the other views.
        // (the environments belong to the UI thread that created them: a WebView2 environment is used from its thread. The views of another
        // UI thread, which WPF accepts once the previous is gone, start their own)
        private static readonly KeyedTaskCache<EnvironmentKey, CoreWebView2Environment> environments = new KeyedTaskCache<EnvironmentKey, CoreWebView2Environment>(CreateWatchedEnvironment);

        internal readonly record struct EnvironmentKey(bool IgnoreCertificateErrors);

        // true when this view was created in the environment of the views that ignore the certificate errors
        private bool ignoreCertificateErrors;
        private static IntPtr parkingWindow;

        private readonly HashSet<string> authenticationAttempts = new HashSet<string>();

        private CoreWebView2Environment environment;
        // the cached environment that this view uses, removed from the cache when its browser process ends
        private EnvironmentKey environmentKey;
        private Task<CoreWebView2Environment> environmentTask;
        private CoreWebView2Controller controller;
        private CoreWebView2 core;
        private bool isCreating;
        private bool isInitialized;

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

        // The size and scale the web view had in its host. While it is parked (its tab is not the selected one) it keeps them: the page would
        // lay itself out again for another size when parked and once more when the tab is shown, and the tab would show the wrong layout for a moment.
        private Rectangle? lastHostBounds;
        private double lastHostScaling = 1.0;

        // The color behind the host, found in the avalonia controls around it: the background a view has while it has not drawn yet
        private Color? hostBackground;

        private bool allowDeveloperTools;
        private double zoomFactor = 1.0;
        private bool isLoading;
        // the page of the web view whose browser process ended, reloaded in the new web view when the application asked for a reload meanwhile
        private string addressOfEndedBrowser;
        private bool isReloadPending;
        // What the application asked and WebView2 did not start yet (NavigationStarting clears it): when the browser process ends meanwhile, this
        // is what the new web view does. A call on the web view of a browser process that ended does not always throw, it can do nothing.
        private string navigationNotStarted;
        private bool reloadNotStarted;

        public WinBrowser(INativeBrowserOwner owner) : base(owner) {
        }

        public bool IsCreated => isInitialized;

        public bool FollowsSchemeRedirects => true;

        /// <summary>
        /// The id of the browser process of the web view, 0 when it is not created (used by the tests that end the process).
        /// </summary>
        internal uint BrowserProcessId => core?.BrowserProcessId ?? 0;

        private uint lastBrowserProcessId;

        // whether the browser process of the web view being created is gone (false when that cannot be told: the failure is then reported)
        private bool HasBrowserProcessEnded() {
            if (lastBrowserProcessId == 0) {
                return false;
            }
            try {
                using var process = System.Diagnostics.Process.GetProcessById((int) lastBrowserProcessId);
                return process.HasExited;
            } catch (ArgumentException) {
                return true; // not running
            } catch (InvalidOperationException) {
                return true;
            } catch (System.ComponentModel.Win32Exception) {
                return false;
            }
        }

        /// <summary>
        /// Identifies the web view that is current: what was started with another one (a request, a dialog) belongs to a web view that is gone
        /// (its browser process ended) and must not be completed on the new one.
        /// </summary>
        internal int CurrentCreation => creationId;

        /// <summary>
        /// The stylesheets and fonts of other origins are served with a CORS header (see <see cref="CorsResourceFetcher"/>): the same origin policy of the
        /// browser is not turned off. Read when each request is made.
        /// </summary>
        public bool IsWebSecurityDisabled { get; set; }

        /// <summary>
        /// Serves the request that the application did not serve with the CORS header, when the web security of the view is disabled.
        /// </summary>
        // cancelled when the view is disposed or its browser restarts: the fetches in flight are of no use any more
        private CancellationTokenSource fetchCancellation = new CancellationTokenSource();

        private void CancelFetches() {
            var old = Interlocked.Exchange(ref fetchCancellation, new CancellationTokenSource());
            old.Cancel();
            old.Dispose();
        }

        internal bool TryFetchWithCors(CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2Deferral deferral, string url, string method, ResourceType resourceType, NameValueCollection headers) {
            if (!IsWebSecurityDisabled || !CorsResourceFetcher.ShouldFetch(url, method, resourceType)) {
                return false;
            }

            var creation = creationId;
            var cancellation = fetchCancellation.Token;
            Task.Run(async () => {
                ResourceResponse response = null;
                byte[] content = Array.Empty<byte>();
                try {
                    response = await CorsResourceFetcher.FetchAsync(url, headers, ignoreCertificateErrors, cancellation).ConfigureAwait(false);
                    if (CorsResourceFetcher.ShouldServe(response)) {
                        content = response.ReadContent();
                    } else {
                        NativeTrace.Write($"fetching {url} with a CORS header answered {response?.StatusCode}: the browser loads it from the network itself");
                        response = null;
                    }
                } catch (Exception e) {
                    // not reachable from here (a proxy, a certificate): the browser loads it from the network itself, as without this
                    NativeTrace.Write($"fetching {url} with a CORS header failed: {e.Message}");
                    response = null;
                }
                RunOnUIThread(() => {
                    if (creation == creationId) {
                        SendResponse(args, deferral, url, response, content, headers?["Origin"]);
                    }
                });
            });
            return true;
        }

        // ---- creation ------------------------------------------------------------------------------------------------

        public void Create(int width, int height) {
            if (isCreating || isInitialized || disposed) {
                return;
            }
            preloadWidth = Math.Max(1, width);
            preloadHeight = Math.Max(1, height);

            // Before the flag: when the window cannot be created the next attach has to be able to try again
            EnsureParkingWindow();
            isCreating = true;
            CreateAsync();
        }

        // Identifies the creation in progress: the browser process can end while a creation awaits, and the one that replaces it must not be mixed up with it
        private int creationId;
        // the web view listens to the end of its browser process (ProcessFailed), which creates it again: until then, a creation that finds the process
        // ended has to create it again itself
        private bool isListeningToProcessFailure;

        private async void CreateAsync() {
            var id = ++creationId;
            try {
                NativeTrace.Write($"creating the web view: runtime folder override={Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER") ?? "none"}, runtime={GetRuntimeVersion()}");
                ignoreCertificateErrors = owner.IgnoreCertificateErrors;
                var key = new EnvironmentKey(ignoreCertificateErrors);
                var task = GetEnvironmentTask(key);
                environmentKey = key;
                environmentTask = task;
                try {
                    environment = await task;
                } catch {
                    // a failed environment must not be kept: the runtime can be installed later, or the folder released
                    ClearEnvironmentTask(key, task);
                    throw;
                }
                NativeTrace.Write("the WebView2 environment is ready, creating the controller");
                if (disposed || id != creationId) {
                    return;
                }

                var created = await environment.CreateCoreWebView2ControllerAsync(parkingWindow);
                if (disposed || id != creationId) {
                    // the view was disposed, or its browser process ended and another creation replaced this one: what this one created is not wanted
                    created.Close();
                    return;
                }

                controller = created;
                NativeTrace.Write("the WebView2 controller was created");
                core = controller.CoreWebView2;
                // the process of the web view that was replaced is not this one: until it is read, the process of this one is not known
                lastBrowserProcessId = 0;
                lastBrowserProcessId = core.BrowserProcessId;
                // first, with nothing awaited before: a browser process that ends from now on is handled by OnProcessFailed
                core.ProcessFailed += OnProcessFailed;
                isListeningToProcessFailure = true;
                await InitializeAsync();
                if (disposed || id != creationId) {
                    return;
                }

                isInitialized = true;
                UpdateWebViewParent();
                ReloadPageOfEndedBrowser();
                NativeTrace.Write("the web view is initialized");
                owner.OnBrowserInitialized();
            } catch (Exception e) {
                if (id != creationId && !disposed) {
                    // replaced by another creation (the browser process ended meanwhile, which released what this one was using): not a failure
                    NativeTrace.Write("the creation of the web view was replaced by another one: " + e.Message);
                    return;
                }
                if (!disposed && IsEndedBrowserError(e) && core != null && isListeningToProcessFailure && HasBrowserProcessEnded()) {
                    // the browser process ended while the web view was being set up: its ProcessFailed, which this web view already listens to,
                    // is posted to the UI thread and creates it again (and keeps the page to reload). Releasing it here would drop that handler.
                    NativeTrace.Write("the browser process ended while the web view was being created, it is created again when that is handled: " + e.Message);
                    return;
                }
                // a web view whose process cannot even be read is dead
                if (!disposed && IsEndedBrowserError(e) && core != null && !isListeningToProcessFailure && (lastBrowserProcessId == 0 || HasBrowserProcessEnded())) {
                    // it ended before the web view listened to it: no ProcessFailed comes, so it is created again here (within the same limit)
                    NativeTrace.Write("the browser process ended before the web view listened to its end, creating the web view again: " + e.Message);
                    ForgetEndedEnvironment();
                    ReleaseEndedBrowser();
                    RestartAfterBrowserProcessExit();
                    return;
                }
                NativeTrace.Write("creating the web view failed: " + e);
                isInitialized = false;
                if (!disposed) {
                    try {
                        ReleaseController();
                    } catch (Exception releaseException) {
                        NativeTrace.Write("releasing the web view that failed to be created failed: " + releaseException);
                    }
                }
                isCreating = false;
                ForgetPageOfEndedBrowser();
                var creationError = e is WebView2RuntimeNotFoundException
                    ? new InvalidOperationException(DescribeMissingRuntime(), e)
                    : e is COMException { HResult: unchecked((int)0x80010106) } // RPC_E_CHANGED_MODE
                        ? new InvalidOperationException("The web views have to be created in a thread that is a single threaded apartment (STA): the UI thread of the application is a multi threaded one.", e)
                        : e;
                ReportError(creationError);
                // what waits for the web view (awaited scripts) is told why it will not come, instead of waiting for it forever
                try {
                    owner.OnBrowserCreationFailed(creationError);
                } catch (Exception ownerException) {
                    NativeTrace.Write("the owner failed to handle the creation failure: " + ownerException);
                }
            }
        }

        // By default the SDK demands an installed WebView2 runtime at least as new as the SDK itself, which fails (and the whole
        // web view with it) on machines whose Evergreen runtime was not updated yet. The oldest runtime with the features used here is enough:
        // ExecuteScriptWithResultAsync (ICoreWebView2_21, stable in the SDK 1.0.2277.86) is the newest of them, after NavigationKind (1901),
        // AdditionalObjects (1661), the custom scheme registrations (1587) and ServerCertificateErrorDetected (1245). It is a runtime version (the
        // SDK 1.0.x.y needs the runtime N.0.x.y): an older runtime fails the creation of the environment with a clear error instead of an invalid
        // cast when one of these is used. A new API from a newer interface has to raise it.
        private const string MinimumRuntimeVersion = "121.0.2277.86";

        /// <summary>
        /// Why no runtime could be used: none is installed, or the one that is installed is older than <see cref="MinimumRuntimeVersion"/>
        /// (both end in the same exception).
        /// </summary>
        private static string DescribeMissingRuntime() {
            const string Download = "Install or update the Evergreen WebView2 Runtime (https://developer.microsoft.com/microsoft-edge/webview2).";
            string installed;
            try {
                installed = CoreWebView2Environment.GetAvailableBrowserVersionString();
            } catch (WebView2RuntimeNotFoundException) {
                installed = null;
            } catch (Exception versionException) {
                NativeTrace.Write("reading the version of the WebView2 runtime failed: " + versionException.Message);
                installed = null;
            }
            return string.IsNullOrEmpty(installed)
                ? "The WebView2 runtime is not installed. " + Download
                : $"The installed WebView2 runtime ({installed}) is older than {MinimumRuntimeVersion}, the oldest version the web view supports. " + Download;
        }

        /// <summary>
        /// The version of the WebView2 runtime that is installed (the evergreen runtime updates itself, so it can change while the application runs).
        /// </summary>
        internal static string GetRuntimeVersion() {
            try {
                return "WebView2 runtime " + CoreWebView2Environment.GetAvailableBrowserVersionString();
            } catch (WebView2RuntimeNotFoundException) {
                return "WebView2 runtime not installed";
            }
        }

        private static Task<CoreWebView2Environment> GetEnvironmentTask(EnvironmentKey key) => environments.Get(key, Thread.CurrentThread);

        private static void ClearEnvironmentTask(EnvironmentKey key, Task<CoreWebView2Environment> task) => environments.Remove(key, task);

        /// <summary>Whether the views created from now on with this setting get an environment that is already kept (for the tests).</summary>
        internal static bool IsEnvironmentKept(bool ignoreCertificateErrors) => environments.Contains(new EnvironmentKey(ignoreCertificateErrors));

        // An environment whose browser process ended is dead: it is forgotten as soon as its process ends, so that the views created from then on
        // get a new one. Not only when a view handles its ProcessFailed: a view that is disposed (or whose creation fails) before it does would
        // leave the dead environment to every view that comes after it.
        private static Task<CoreWebView2Environment> CreateWatchedEnvironment(EnvironmentKey key) {
            Task<CoreWebView2Environment> task = null;
            task = CreateAndWatch();
            return task;

            async Task<CoreWebView2Environment> CreateAndWatch() {
                var environment = await CreateEnvironmentAsync(key);
                environment.BrowserProcessExited += (_, e) => {
                    NativeTrace.Write($"the browser process of a WebView2 environment ended ({e.BrowserProcessExitKind}): the environment is not used anymore");
                    ClearEnvironmentTask(key, task);
                };
                return environment;
            }
        }

        private static Task<CoreWebView2Environment> CreateEnvironmentAsync(EnvironmentKey key) {
            var settings = WebView.Settings;

            // the schemes have to be registered so they behave like http(s) (authority, secure context, cors)
            var registrations = new List<CoreWebView2CustomSchemeRegistration>();
            foreach (var scheme in Schemes) {
                var registration = new CoreWebView2CustomSchemeRegistration(scheme) {
                    TreatAsSecure = true,
                    HasAuthorityComponent = true
                };
                // the pages of the application schemes only (a page of another origin cannot load their resources)
                foreach (var allowed in Schemes) {
                    registration.AllowedOrigins.Add(allowed + "://*");
                }
                registrations.Add(registration);
            }

            // CustomSchemeRegistrations is null unless the options are created with the list of registrations
            var options = new CoreWebView2EnvironmentOptions(
                additionalBrowserArguments: BuildBrowserArguments(settings, key, settings.GetRemoteDebuggingPort()),
                language: null,
                targetCompatibleBrowserVersion: MinimumRuntimeVersion,
                allowSingleSignOnUsingOSPrimaryAccount: false,
                customSchemeRegistrations: registrations);

            // the browser process of an environment is tied to its user data folder: the views that ignore certificate errors have their own
            var folderSuffix = GetFolderSuffix(key);
            string userDataFolder;
            if (settings.PersistCache) {
                var appName = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "WebViewControl";
                userDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebViewControl", appName + folderSuffix);
            } else {
                userDataFolder = settings.CachePath + folderSuffix;
                // The cache is discarded when the process ends. The browser process can outlive the host for a moment and keep the files
                // locked, so what cannot be deleted then is deleted by the next run (see DeleteStaleCacheFolders).
                AppDomain.CurrentDomain.ProcessExit += (_, __) => TryDeleteFolder(userDataFolder, attempts: 5);
                DeleteStaleCacheFolders(userDataFolder);
            }

            return CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder, options);
        }

        /// <param name="debuggingPort">The port of the remote debugging (CDP) of the plain views, 0 for none (see <see cref="GlobalSettings.GetRemoteDebuggingPort"/>).</param>
        internal static string BuildBrowserArguments(GlobalSettings settings, EnvironmentKey key, int debuggingPort) {
            // the views are created before they are hosted (preload), the native occlusion calculation would consider them hidden
            var disabledFeatures = new List<string> { "CalculateNativeWinOcclusion" };
            var arguments = new List<string>();
            if (settings.EnableVideoAutoplay) {
                arguments.Add("--autoplay-policy=no-user-gesture-required");
            }

            // Remote debugging (CDP), in the builds with REMOTE_DEBUG_SUPPORT, from WEBVIEW_REMOTE_DEBUGGING_PORT. A browser process has one port, and the
            // views ignoring certificate errors have their own, so each environment takes the next port: the port itself
            // for the plain views, +1 ignoring certificate errors. A "remote-debugging-port" switch of the application wins.
            if (debuggingPort > 0 && !settings.CommandLineSwitches.Any(item => item.Key.TrimStart('-') == "remote-debugging-port")) {
                var port = debuggingPort + (key.IgnoreCertificateErrors ? 1 : 0);
                NativeTrace.Write($"remote debugging (CDP) of the web views {(key.IgnoreCertificateErrors ? "ignoring certificate errors " : "")}on http://localhost:{port}");
                arguments.Add("--remote-debugging-port=" + port);
            }

            foreach (var item in settings.CommandLineSwitches) {
                var name = item.Key.StartsWith("-") ? item.Key : "--" + item.Key;
                if (name == "--disable-features" && item.Value != null) {
                    disabledFeatures.AddRange(item.Value.Split(','));
                } else {
                    arguments.Add(string.IsNullOrEmpty(item.Value) ? name : $"{name}={QuoteSwitchValue(item.Value)}");
                }
            }

            arguments.Add("--disable-features=" + string.Join(",", disabledFeatures));
            return string.Join(" ", arguments);
        }

        // The arguments are one space separated string: a value with spaces has to be quoted to stay one argument
        private static string QuoteSwitchValue(string value) {
            if (value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) {
                return value;
            }
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        // (the views without web security had their own folder in previous versions: the ones a previous run left behind are still cleaned up)
        private const string NoSecurityFolderSuffix = "-nosecurity";
        private const string IgnoreCertificatesFolderSuffix = "-nocertcheck";

        /// <summary>The environments have their own user data folder (their own browser process): the suffix tells which.</summary>
        internal static string GetFolderSuffix(EnvironmentKey key) =>
            key.IgnoreCertificateErrors ? IgnoreCertificatesFolderSuffix : string.Empty;

        /// <summary>True for the name of a cache folder that was generated by the control (the ones that a previous run can leave behind).</summary>
        internal static bool IsGeneratedCacheFolderName(string name) => GeneratedCacheFolderName.IsMatch(name);

        private static void TryDeleteFolder(string folder, int attempts = 1) {
            for (var attempt = 0; attempt < attempts; attempt++) {
                try {
                    if (Directory.Exists(folder)) {
                        Directory.Delete(folder, recursive: true);
                    }
                    return;
                } catch {
                    // the browser process may still be releasing files: try again, the leftovers are deleted by the next run
                    if (attempt + 1 < attempts) {
                        Thread.Sleep(200);
                    }
                }
            }
        }

        // the default cache folders of the runs that ended without being able to delete them (see GlobalSettings.CachePath)
        private static readonly Regex GeneratedCacheFolderName = new Regex("^WebView[0-9a-f]{32}[0-9]+(" + NoSecurityFolderSuffix + ")?(" + IgnoreCertificatesFolderSuffix + ")?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static int staleFoldersDeleted;

        /// <summary>
        /// Deletes the cache folders that a previous run left behind (the files were still locked by the browser process when it
        /// exited, or the process was killed). Only the folders with the generated name are touched, and never one that is in use: the
        /// browser keeps the "lockfile" of the folder open while it runs.
        /// </summary>
        private static void DeleteStaleCacheFolders(string currentFolder) {
            if (Interlocked.Exchange(ref staleFoldersDeleted, 1) != 0) {
                return;
            }

            Task.Run(() => {
                try {
                    var root = Path.GetDirectoryName(Path.GetFullPath(currentFolder));
                    if (root == null || !Directory.Exists(root)) {
                        return;
                    }
                    foreach (var folder in Directory.EnumerateDirectories(root)) {
                        if (!IsGeneratedCacheFolderName(Path.GetFileName(folder)) || string.Equals(Path.GetFullPath(folder), Path.GetFullPath(currentFolder), StringComparison.OrdinalIgnoreCase)) {
                            continue;
                        }
                        if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) < TimeSpan.FromMinutes(10) || IsInUse(folder)) {
                            continue;
                        }
                        TryDeleteFolder(folder);
                    }
                } catch (Exception e) {
                    NativeTrace.Write("could not delete the cache folders of previous runs: " + e);
                }
            });
        }

        private static bool IsInUse(string folder) {
            // WebView2 keeps its profile (and the lock file that the browser process holds while it runs) in the EBWebView folder of the user data folder
            return IsLockFileHeld(Path.Combine(folder, "EBWebView", "lockfile")) || IsLockFileHeld(Path.Combine(folder, "lockfile"));
        }

        private static bool IsLockFileHeld(string lockFile) {
            if (!File.Exists(lockFile)) {
                return false;
            }
            try {
                using (new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                    return false;
                }
            } catch (IOException) {
                return true; // the browser process of another run has it open
            } catch (UnauthorizedAccessException) {
                return true;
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
            // The default. Turning it off also stops the drags that start inside the page (an entity dragged from the tree to a flow): the drops
            // of a WebView2 go through the drop target of its window. External drops are accepted, the pages handle them.
            controller.AllowExternalDrop = true;
            controller.ShouldDetectMonitorScaleChanges = false; // the scale is the one of the avalonia host
            controller.ZoomFactor = zoomFactor;

            foreach (var scheme in Schemes) {
                core.AddWebResourceRequestedFilter(scheme + "://*", CoreWebView2WebResourceContext.All);
            }

            // the requests to the web are offered to the application too (BeforeResourceLoad), which can serve them (unpublished images, for example);
            // the ones it does not serve go to the network
            foreach (var scheme in ExternalSchemes) {
                core.AddWebResourceRequestedFilter(scheme + "://*", CoreWebView2WebResourceContext.All);
            }

            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.ContentLoading += OnContentLoading;
            core.NavigationCompleted += OnNavigationCompleted;
            core.DocumentTitleChanged += OnDocumentTitleChanged;
            core.SourceChanged += OnSourceChanged; // also the url changes without a navigation (history.pushState, fragments)
            core.HistoryChanged += OnHistoryChanged; // what can go back or forward changes with it, and the source event comes first
            core.NewWindowRequested += OnNewWindowRequested;
            core.DownloadStarting += OnDownloadStarting;
            core.WebMessageReceived += OnWebMessageReceived;
            core.ScriptDialogOpening += OnScriptDialogOpening;
            core.BasicAuthenticationRequested += OnBasicAuthenticationRequested;
            core.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
            controller.MoveFocusRequested += OnMoveFocusRequested;

            // the bridge runs before any script of the page (it only does something in the top frame)
            await core.AddScriptToExecuteOnDocumentCreatedAsync(NativeBridgeScript.Source);

            SetFileDialogsDisabled(owner.FileDialogsDisabled);
        }

        /// <summary>
        /// WebView2 has no event for the file chooser, so the engine is asked through the DevTools protocol not to open it: the choosers of
        /// the pages (an input, a label, showPicker) are then suppressed by the browser itself and the page cannot turn that off.
        /// The script of the bridge stays as a second barrier, and the only one for the pickers of the File System Access API.
        /// </summary>
        public void SetFileDialogsDisabled(bool disabled) {
            if (core == null || disposed) {
                return;
            }
            // (the protocol calls of a session are handled in order)
            CallProtocol("Page.enable", "{}");
            CallProtocol("Page.setInterceptFileChooserDialog", "{\"enabled\":" + (disabled ? "true" : "false") + "}");
        }

        // ---- hosting -------------------------------------------------------------------------------------------------

        private static void EnsureParkingWindow() {
            if (parkingWindow != IntPtr.Zero && Win32.IsWindow(parkingWindow)) {
                return;
            }

            // a visible (not minimized) top level window, far outside of the screen: the web views kept in it render normally, the user never sees it
            parkingWindow = Win32.CreateWindowEx(Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE, "Static", "WebViewControl parking window",
                                                 Win32.WS_POPUP | Win32.WS_CLIPCHILDREN, -32000, -32000, 4096, 2560, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (parkingWindow == IntPtr.Zero) {
                throw new InvalidOperationException("Could not create the window that hosts the web views until they are attached");
            }
            Win32.ShowWindow(parkingWindow, Win32.SW_SHOWNOACTIVATE);
        }

        public void SetHostBackgroundColor(Color color) {
            hostBackground = color;
        }

        public (IntPtr handle, string descriptor) CreateHostHandle(IntPtr parent) {
            Create(800, 600);

            if (hostWindow == IntPtr.Zero || !Win32.IsWindow(hostWindow)) {
                // Not WS_CLIPCHILDREN: the window paints its background under the web view, which shows until the web view draws its first frame
                hostWindow = Win32.CreateWindowEx(0, HostWindowClass.NameFor(hostBackground ?? WebView.Settings.BackgroundColor), string.Empty, Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_CLIPSIBLINGS,
                                                  0, 0, 1, 1, parent, IntPtr.Zero, Win32.GetModuleHandle(null), IntPtr.Zero);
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
        /// and keeps the size it last had in a host, or the size it was preloaded with when it never had one (see the comment of <see cref="hostWindow"/>).
        /// </summary>
        private void UpdateWebViewParent() {
            if (controller == null || core == null) {
                return;
            }

            try {
                ApplyWebViewParent();
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                // the browser process ended and its ProcessFailed is not processed yet (it is posted to the UI thread): the controller is dead, and the
                // exit takes care of the rest. A layout or detach must not throw because of it.
                NativeTrace.Write($"the web view could not be moved or resized, its browser process ended: {e.Message}");
            }
        }

        private void ApplyWebViewParent() {
            if (isHostAttached && HostHasSize && hostWindow != IntPtr.Zero) {
                if (controller.ParentWindow != hostWindow) {
                    controller.ParentWindow = hostWindow;
                    controller.NotifyParentWindowPositionChanged();
                }
                lastHostScaling = scaling;
                lastHostBounds = new Rectangle(0, 0, (int)Math.Round(hostWidth * scaling), (int)Math.Round(hostHeight * scaling));
                controller.RasterizationScale = lastHostScaling;
                controller.Bounds = lastHostBounds.Value;
            } else {
                if (controller.ParentWindow != parkingWindow) {
                    controller.ParentWindow = parkingWindow;
                }
                controller.RasterizationScale = lastHostBounds.HasValue ? lastHostScaling : 1.0;
                controller.Bounds = lastHostBounds ?? new Rectangle(0, 0, preloadWidth, preloadHeight);
            }
            controller.IsVisible = true;
        }

        // ---- the web view of a browser process that ended --------------------------------------------------------------

        // When the browser process ends, WebView2 posts ProcessFailed to the UI thread: until it is handled, the controller and the web view are
        // still set but dead, and every call on them throws. What the application asks meanwhile (a navigation, a property, the focus) must not
        // throw because of it: ProcessFailed comes next and creates the web view again (a navigation asked meanwhile is remembered for it).

        // what a call on the web view of a browser process that ended throws: a COMException (0x8007139F), which the WebView2 SDK wraps in an
        // InvalidOperationException ("CoreWebView2 members cannot be accessed after the WebView2 control is disposed") for some of its members
        private static bool IsEndedBrowserError(Exception e) => e is COMException || e is InvalidOperationException { InnerException: COMException };

        private T ReadFromLiveBrowser<T>(Func<T> read, T fallback, string what) {
            try {
                return read();
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                NativeTrace.Write($"{what} could not be read, the browser process ended: {e.Message}");
                return fallback;
            }
        }

        private bool CallLiveBrowser(Action call, string what) {
            try {
                call();
                return true;
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                NativeTrace.Write($"{what} was not done, the browser process ended: {e.Message}");
                return false;
            }
        }

        // ---- state ---------------------------------------------------------------------------------------------------

        public string Address => core == null ? null : ReadFromLiveBrowser(() => core.Source, null, "the address");

        public override string Title => core == null ? null : ReadFromLiveBrowser(() => core.DocumentTitle, null, "the title");

        public bool CanGoBack => core != null && ReadFromLiveBrowser(() => core.CanGoBack, false, "CanGoBack");

        public bool CanGoForward => core != null && ReadFromLiveBrowser(() => core.CanGoForward, false, "CanGoForward");

        public bool IsLoading => isLoading;

        public double ZoomFactor {
            get => controller == null ? zoomFactor : ReadFromLiveBrowser(() => controller.ZoomFactor, zoomFactor, "the zoom");
            set {
                zoomFactor = value;
                if (controller != null) {
                    // (the new web view is created with zoomFactor)
                    CallLiveBrowser(() => controller.ZoomFactor = value, "the zoom");
                }
            }
        }

        public bool AreDeveloperToolsAllowed {
            get => allowDeveloperTools;
            set {
                allowDeveloperTools = value;
                if (core != null) {
                    CallLiveBrowser(() => core.Settings.AreDevToolsEnabled = value, "allowing the developer tools");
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
            if (addressOfEndedBrowser != null) {
                // the web view was created again and the application loads another page: if the browser process ends again before a page commits,
                // this is the page to show again (the one it replaces is not wanted anymore)
                addressOfEndedBrowser = url;
            }
            navigationNotStarted = url;
            reloadNotStarted = false;
            // (when the browser process ended, the page asked for is the one the new web view loads: see RememberPageOfEndedBrowser)
            CallLiveBrowser(() => core.Navigate(url), "the navigation");
        }

        private static bool IsBlankAddress(string address) => string.IsNullOrEmpty(address) || address == UrlHelper.AboutBlankUrl;

        public void Reload(bool ignoreCache) {
            if (core == null) {
                // while the web view is created again after its browser process ended, the page it was showing is loaded once it is created
                // (once, however many reloads are asked). Before the first creation there is nothing to reload.
                isReloadPending = addressOfEndedBrowser != null;
                return;
            }
            reloadNotStarted = true;
            var reloaded = CallLiveBrowser(() => {
                if (addressOfEndedBrowser != null && IsBlankAddress(core.Source) && Uri.TryCreate(addressOfEndedBrowser, UriKind.Absolute, out _)) {
                    // the web view is created again but its page is not (yet) loaded: reloading the blank page would show nothing
                    core.Navigate(addressOfEndedBrowser);
                } else if (ignoreCache) {
                    CallProtocol("Page.reload", "{\"ignoreCache\":true}");
                } else {
                    core.Reload();
                }
            }, "the reload");
            if (!reloaded) {
                // the new web view loads the page again (its address is remembered from the dead one when it can still be read)
                isReloadPending = true;
            }
        }

        public void GoBack() {
            if (core != null) {
                CallLiveBrowser(() => {
                    if (core.CanGoBack) {
                        core.GoBack();
                    }
                }, "going back");
            }
        }

        public void GoForward() {
            if (core != null) {
                CallLiveBrowser(() => {
                    if (core.CanGoForward) {
                        core.GoForward();
                    }
                }, "going forward");
            }
        }

        public void RunScript(string script, Action<string> onError = null) {
            if (core == null || disposed) {
                return;
            }
            // results (and errors thrown while the script runs) are reported through the bridge. A script that cannot be parsed is not: the
            // plain ExecuteScriptAsync answers "null" to it, the result object says that it failed
            Task<CoreWebView2ExecuteScriptResult> execution;
            try {
                execution = core.ExecuteScriptWithResultAsync(script);
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                // the evaluations that wait for it are aborted when the web view is created again (its context is released)
                NativeTrace.Write($"a script was not run, the browser process ended: {e.Message}");
                return;
            }
            execution.ContinueWith(t => {
                // (the owner is called back in the UI thread, the continuation runs in the thread pool)
                RunOnUIThread(() => {
                    if (t.IsFaulted) {
                        var error = t.Exception.GetBaseException();
                        if (onError != null) {
                            // whoever waits for the result is told: it would wait for the timeout otherwise
                            onError(error.Message);
                        } else {
                            ReportError(error);
                        }
                    } else if (t.IsCompletedSuccessfully && !t.Result.Succeeded && onError != null) {
                        onError(t.Result.Exception?.Message ?? "The script could not be run");
                    }
                });
            }, CancellationToken.None, TaskContinuationOptions.NotOnCanceled, TaskScheduler.Default);
        }

        /// <summary>Calls a Chrome DevTools Protocol method and returns its result (for the tests: a real user gesture can only be made through the protocol).</summary>
        internal Task<string> CallProtocolAsync(string method, string parametersJson) => core.CallDevToolsProtocolMethodAsync(method, parametersJson);

        private void CallProtocol(string method, string parametersJson) {
            Task<string> call;
            try {
                call = core.CallDevToolsProtocolMethodAsync(method, parametersJson);
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                NativeTrace.Write($"{method} was not called, the browser process ended: {e.Message}");
                return;
            }
            call.ContinueWith(t => RunOnUIThread(() => ReportError(t.Exception)), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        // ---- developer tools -----------------------------------------------------------------------------------------

        public void ShowDeveloperTools() {
            AreDeveloperToolsAllowed = true;
            if (core != null) {
                CallLiveBrowser(core.OpenDevToolsWindow, "opening the developer tools");
            }
        }

        public void CloseDeveloperTools() {
            // WebView2 has no api to close the developer tools window, it is closed by the user
        }

        // ---- focus and edit commands ---------------------------------------------------------------------------------

        public void Focus() {
            if (controller != null) {
                CallLiveBrowser(() => controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic), "the focus");
            }
        }

        public void Cut() => PerformEditCommand("cut");

        public void Copy() => PerformEditCommand("copy");

        public void Paste() => PerformEditCommand("paste");

        public void SelectAll() => PerformEditCommand("selectAll");

        public void Undo() => PerformEditCommand("undo");

        public void Redo() => PerformEditCommand("redo");

        public void Delete() => PerformEditCommand("delete");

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
                // the full paths of the files that were dropped on the page (see NativeBridge.js): only the frames of the application
                var files = e.AdditionalObjects;
                if (files != null && files.Count > 0) {
                    if (!IsTrustedFrame(e.Source)) {
                        NativeTrace.Write("ignored dropped files from a frame that is not trusted: " + e.Source);
                        return;
                    }
                    var paths = new List<string>();
                    foreach (var file in files) {
                        if (file is CoreWebView2File { Path: { Length: > 0 } path }) {
                            paths.Add(path);
                        }
                    }
                    owner.OnExternalFilesDropped(paths.ToArray());
                    return;
                }

                string message;
                try {
                    message = e.TryGetWebMessageAsString();
                } catch (ArgumentException) {
                    // the page posted something that is not a string (a frame can post anything): not a message of the bridge
                    NativeTrace.Write("ignored a message that is not a string from " + e.Source);
                    return;
                }
                if (message != null) {
                    // only the top document is bridged (NativeBridge.js enforces it on the page side, which a frame can skip), except
                    // for the drag of files that is tracked in every frame
                    if (!BridgeMessageFilter.ShouldBridge(message, e.Source, core?.Source, Schemes)) {
                        NativeTrace.Write("ignored a message from a frame of another origin: " + e.Source);
                        return;
                    }
                    owner.OnScriptMessage(message);
                }
            });
        }

        /// <summary>
        /// Whether a frame can report the drag and drop of files: it has the origin of the top document or is served by the application.
        /// </summary>
        private bool IsTrustedFrame(string source) => BridgeMessageFilter.IsTrustedFrame(source, core?.Source, Schemes);

        private static bool IsBackForward(CoreWebView2NavigationStartingEventArgs e) {
            try {
                return e.NavigationKind == CoreWebView2NavigationKind.BackOrForward;
            } catch (Exception) {
                return false; // a runtime that does not report it: the navigation is not known to be a history one
            }
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e) {
            // Only the navigation that was asked: WebView2 raises this some time after Navigate, so the start of an earlier one (the reload after
            // a restart, a navigation of the page) can come after the application asked for another one, which has not started yet.
            if (navigationNotStarted != null && UrlHelper.IsSameAddress(e.Uri, navigationNotStarted)) {
                navigationNotStarted = null;
            }
            // (a reload of a new web view whose page is not loaded yet navigates to the page of the ended one: see Reload)
            if (reloadNotStarted && (UrlHelper.IsSameAddress(e.Uri, core?.Source) || UrlHelper.IsSameAddress(e.Uri, addressOfEndedBrowser))) {
                reloadNotStarted = false;
            }
            Guard(() => {
                authenticationAttempts.Clear();
                // what started it comes with the event (also the history navigations of the page: history.back(), the mouse buttons)
                if (owner.OnNavigating(e.Uri, "GET", isMainFrame: true, IsBackForward(e))) {
                    e.Cancel = true;
                    return;
                }
                isLoading = true;
            });
        }

        private void OnFrameNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e) {
            Guard(() => {
                if (owner.OnNavigating(e.Uri, "GET", isMainFrame: false, IsBackForward(e))) {
                    e.Cancel = true;
                }
            });
        }

        private void OnContentLoading(object sender, CoreWebView2ContentLoadingEventArgs e) {
            Guard(() => {
                var address = Address;
                if (!string.IsNullOrEmpty(address) && address != UrlHelper.AboutBlankUrl) {
                    // the page that was reloaded (or the one the application loaded instead) is shown: the previous one is not needed
                    addressOfEndedBrowser = null;
                    isReloadPending = false;
                    // What the application asked and did not start yet stays, unless it is this page: the page that commits can be an earlier one
                    // (the application asked for another while it was loading). The reload not started yet is cleared when it starts.
                    if (UrlHelper.IsSameAddress(address, navigationNotStarted)) {
                        navigationNotStarted = null;
                    }
                }
                owner.OnAddressChanged(address);
                owner.OnNavigationCommitted(address);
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

        private void OnHistoryChanged(object sender, object e) {
            Guard(() => owner.OnAddressChanged(Address));
        }

        private void OnSourceChanged(object sender, CoreWebView2SourceChangedEventArgs e) {
            Guard(() => owner.OnAddressChanged(Address));
        }

        private void OnDocumentTitleChanged(object sender, object e) {
            Guard(NotifyTitle);
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e) {
            e.Handled = true; // never opens a window of the browser
            Guard(() => owner.OnPopupRequested(e.Uri));
        }

        /// <summary>How many confirmations of leaving a page (beforeunload) were accepted (for the tests).</summary>
        internal int AcceptedLeavePageConfirmations { get; private set; }

        /// <summary>How many downloads were cancelled (for the tests).</summary>
        internal int CancelledDownloads { get; private set; }

        private void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e) {
            // Downloads are not supported (as with WKWebView): without this, WebView2 writes the file to the Downloads folder of the user,
            // asked by any frame (<a download>, a response served as an attachment), without the application knowing
            e.Cancel = true;
            e.Handled = true; // no download flyout either
            CancelledDownloads++;
            NativeTrace.Write("a download was cancelled: downloads are not supported");
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e) {
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) {
                ForgetEndedEnvironment();
            }
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) {
                var reason = e.Reason == CoreWebView2ProcessFailedReason.OutOfMemory ? ProcessTerminationReason.OutOfMemory :
                             e.Reason == CoreWebView2ProcessFailedReason.Terminated ? ProcessTerminationReason.Killed : ProcessTerminationReason.Crashed;
                var restart = e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited && !disposed;
                if (restart) {
                    // Before the application is told: what its handler does (a navigation, a script) waits for the new web view instead of reaching the dead one
                    ReleaseEndedBrowser();
                }
                // after the page is remembered: the web view of a browser process that ended is released, and cannot tell its page anymore
                var details = DescribeProcessFailure(e, restart ? addressOfEndedBrowser : null);
                Guard(() => owner.OnProcessTerminated(reason, details));
                if (restart && !disposed) {
                    RestartAfterBrowserProcessExit();
                }
            } else {
                // the other failures (an unresponsive renderer, a utility process...) are not reported to the application
                NativeTrace.Write($"process failure ignored: {e.ProcessFailedKind} ({e.Reason}, exit code {e.ExitCode})");
            }
        }

        private void ForgetEndedEnvironment() {
            if (environmentTask != null) {
                // The environment of this view is dead: the views created from now on need a new one. Only this one: the environments of the
                // other browser processes are alive, and every view of the dead process gets this event, after one of them may have created the new one.
                ClearEnvironmentTask(environmentKey, environmentTask);
            }
        }

        /// <summary>
        /// The controller and the web view of a browser process that ended are dead: any call on them (the bounds of the next layout, the parent
        /// window of a tab switch) throws, so they are released, keeping the page they showed, to be created again in a new browser process.
        /// </summary>
        private void ReleaseEndedBrowser() {
            isInitialized = false;
            CancelFetches();
            creationId++; // a creation in progress is over: the one that restarts is the current one
            Guard(RememberPageOfEndedBrowser);
            Guard(ReleaseController);
            isCreating = false;
        }

        // A browser process that keeps ending (a broken runtime, a policy that kills it) must not be started again forever: after this many
        // restarts within the window, the view is not created again and what waits for it fails.
        private const int MaxBrowserProcessRestarts = 3;
        private static readonly TimeSpan BrowserProcessRestartsWindow = TimeSpan.FromMinutes(1);

        // when the last restarts happened
        private readonly Queue<DateTime> browserProcessRestarts = new Queue<DateTime>();

        /// <summary>
        /// Creates the web view again, in a new browser process, so that the view works again without waiting for its host to be attached again:
        /// what the application does after the termination is reported (a reload, scripts) runs on it once it is created.
        /// </summary>
        private void RestartAfterBrowserProcessExit() {
            var now = DateTime.UtcNow;
            while (browserProcessRestarts.Count > 0 && now - browserProcessRestarts.Peek() > BrowserProcessRestartsWindow) {
                browserProcessRestarts.Dequeue();
            }

            if (browserProcessRestarts.Count >= MaxBrowserProcessRestarts) {
                var error = new InvalidOperationException($"The WebView2 browser process ended {browserProcessRestarts.Count + 1} times in less than " +
                                                          $"{BrowserProcessRestartsWindow.TotalSeconds:0} seconds: the web view is not created again. {GetRuntimeVersion()}.");
                NativeTrace.Write(error.Message);
                ForgetPageOfEndedBrowser();
                ReportError(error);
                Guard(() => owner.OnBrowserCreationFailed(error));
                return;
            }

            browserProcessRestarts.Enqueue(now);
            NativeTrace.Write($"the browser process ended, creating the web view again (restart {browserProcessRestarts.Count} of {MaxBrowserProcessRestarts} within the last {BrowserProcessRestartsWindow.TotalSeconds:0} seconds)");
            // not from within the event of the web view that is gone
            UIThread.Post(() => {
                if (!disposed) {
                    Guard(() => Create(preloadWidth, preloadHeight));
                }
            });
        }

        /// <summary>
        /// Keeps the address of the page the web view was showing, which is gone with the web view, to load it again in the new one (see <see cref="Reload"/>).
        /// It stays out of the details of the termination, which are reported and logged: an address can carry tokens in its query string.
        /// </summary>
        private void RememberPageOfEndedBrowser() {
            var navigation = navigationNotStarted;
            var reload = reloadNotStarted;
            navigationNotStarted = null;
            reloadNotStarted = false;
            if (navigation != null) {
                // a navigation the dead web view did not start: its page is the one to show, not the one the dead web view was showing
                addressOfEndedBrowser = navigation;
                isReloadPending = true;
                return;
            }
            if (reload) {
                isReloadPending = true; // a reload the dead web view did not start (the page is the one read below)
            }
            string address;
            try {
                address = Address;
            } catch (Exception e) {
                // the web view of a browser process that ended can throw on any call: the page is lost, the termination is reported anyway
                NativeTrace.Write("the address of the web view of the ended browser process could not be read: " + e.Message);
                return;
            }
            // a view that ended again before its reloaded page committed shows a blank one: the page it was reloading is the one to keep
            if (!string.IsNullOrEmpty(address) && address != UrlHelper.AboutBlankUrl) {
                addressOfEndedBrowser = address;
            }
        }

        private void ReloadPageOfEndedBrowser() {
            var address = addressOfEndedBrowser;
            var reload = isReloadPending;
            // the address is kept until a page commits (see OnContentLoading): the new web view can end before it does
            isReloadPending = false;
            if (reload && Uri.TryCreate(address, UriKind.Absolute, out _)) {
                NativeTrace.Write($"reloading the page of the browser process that ended: {address}");
                // what the application queued meanwhile (a navigation) runs after this, when the owner is told that the web view is initialized
                navigationNotStarted = address; // (the new browser process can end too before it starts)
                if (!CallLiveBrowser(() => core.Navigate(address), "reloading the page of the browser process that ended")) {
                    isReloadPending = true; // the new browser process ended too: the next web view reloads it
                }
            }
        }

        private void ForgetPageOfEndedBrowser() {
            addressOfEndedBrowser = null;
            isReloadPending = false;
            navigationNotStarted = null;
            reloadNotStarted = false;
        }

        /// <param name="pageOfEndedBrowser">The page of a web view that is already released, whose origin goes with the details (null when the application reads it from the web view).</param>
        private string DescribeProcessFailure(CoreWebView2ProcessFailedEventArgs e, string pageOfEndedBrowser) {
            var details = new StringBuilder($"kind {e.ProcessFailedKind}, reason {e.Reason}, exit code {e.ExitCode} (0x{e.ExitCode:X8})");
            try {
                if (!string.IsNullOrEmpty(e.ProcessDescription)) {
                    details.Append($", process '{e.ProcessDescription}'");
                }

                // what the failed process was showing
                var frames = e.FrameInfosForFailedProcess;
                if (frames != null && frames.Count > 0) {
                    details.Append(", frames [");
                    details.Append(string.Join("; ", frames.Take(5).Select(frame => (string.IsNullOrEmpty(frame.Name) ? "" : frame.Name + " ") + UrlHelper.GetOriginToReport(frame.Source))));
                    details.Append(frames.Count > 5 ? $"; ... {frames.Count - 5} more]" : "]");
                }

                if (!string.IsNullOrEmpty(pageOfEndedBrowser)) {
                    details.Append($", page origin '{UrlHelper.GetOriginToReport(pageOfEndedBrowser)}'");
                }
            } catch (Exception describeException) {
                // the core can be gone already: what was collected is enough
                details.Append($", (more details not available: {describeException.GetType().Name})");
            }
            return details.ToString();
        }

        private void OnScriptDialogOpening(object sender, CoreWebView2ScriptDialogOpeningEventArgs e) {
            var deferral = e.GetDeferral();
            var creation = creationId;

            // the page is blocked until the deferral completes: it must complete once, whatever the handler of the owner does
            var answered = new OnceOnly();
            void Finish(bool accepted, string text) {
                if (!answered.TryEnter()) {
                    return;
                }
                // the answer can come after the view was closed (and from any thread): the deferral is gone with the core by then
                RunOnUIThread(() => {
                    if (creation != creationId) {
                        return; // the deferral is gone with the web view of a browser process that ended
                    }
                    try {
                        if (accepted) {
                            CallLiveBrowser(() => {
                                e.ResultText = text ?? string.Empty;
                                e.Accept();
                            }, "answering the dialog");
                        }
                    } finally {
                        CompleteDeferral(deferral);
                    }
                });
            }

            Guard(() => {
                if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload) {
                    // The confirmation of leaving the page is not a dialog of the application (it has no kind for it, and WKWebView leaves without asking):
                    // the page is left. Declining would keep it, silently cancelling the navigation of the application.
                    AcceptedLeavePageConfirmations++;
                    Finish(true, null);
                    return;
                }

                var kind = e.Kind == CoreWebView2ScriptDialogKind.Prompt ? JavascriptDialogKind.Prompt :
                           e.Kind == CoreWebView2ScriptDialogKind.Confirm ? JavascriptDialogKind.Confirm : JavascriptDialogKind.Alert;

                var handled = owner.OnJavascriptDialog(kind, e.Message, e.DefaultText, Finish);

                if (!handled) {
                    Finish(false, null); // dismissed
                }
            }, () => Finish(false, null)); // the handler of the owner failed: dismiss it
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
                // AlwaysAllow is remembered for the host: only the views of the isolated environment (created ignoring the errors) may use it
                var allow = ignoreCertificateErrors && owner.OnCertificateError(host);
                e.Action = allow ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow : CoreWebView2ServerCertificateErrorAction.Default;
            });
        }

        private void OnMoveFocusRequested(object sender, CoreWebView2MoveFocusRequestedEventArgs e) {
            // tab navigation reached the end of the page, give the focus back to the avalonia window
            e.Handled = true;
            Guard(owner.OnFocusLeft);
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

                if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase) && !IsExternalUrl(url)) {
                    // cors preflight, there is nothing to ask the owner
                    resourceRequest.Complete(new ResourceResponse { StatusCode = 204 });
                    return;
                }

                owner.OnResourceRequested(resourceRequest);
            }, () => CompleteDeferral(deferral));
        }

        internal void SendResponse(CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2Deferral deferral, string url, ResourceResponse response, byte[] content, string requestOrigin) {
            try {
                if (response == null && IsExternalUrl(url)) {
                    return; // not served by the application: the browser loads it from the network
                }

                var status = response?.StatusCode ?? 404;
                var headers = NativeResponseHeaders.Build(response, status, content.Length, requestOrigin);

                var headersText = new StringBuilder();
                foreach (var key in headers.AllKeys) {
                    headersText.Append(key).Append(": ").Append(headers[key]).Append("\r\n");
                }

                NativeTrace.Write($"resource response: {status} {headers["Content-Type"]} {content.Length} bytes {url}");

                var stream = content.Length > 0 ? new MemoryStream(content) : null;
                args.Response = environment.CreateWebResourceResponse(stream, status, ((HttpStatusCode)status).ToString(), headersText.ToString());
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                // the browser process ended and its ProcessFailed is not handled yet: the request is gone with it
                NativeTrace.Write($"the response to {url} was not sent, the browser process ended: {e.Message}");
            } catch (Exception e) {
                ReportError(e);
            } finally {
                CompleteDeferral(deferral);
            }
        }

        private static void CompleteDeferral(CoreWebView2Deferral deferral) {
            try {
                deferral.Complete();
            } catch (Exception e) when (IsEndedBrowserError(e)) {
                NativeTrace.Write($"a deferral was not completed, the browser process ended: {e.Message}");
            }
        }

        // ---- helpers -------------------------------------------------------------------------------------------------

        /// <summary>
        /// Unsubscribes from the web view and closes its controller (and so its browser process and window): when the view is disposed, and when
        /// its creation failed half way, so that the next attempt does not start another one on top of it.
        /// </summary>
        private void ReleaseController() {
            // The fields are cleared first, so that nothing uses them again even when this fails: the web view and the controller
            // of a browser process that ended throw on any call.
            var released = core;
            core = null;
            var closed = controller;
            controller = null;
            isListeningToProcessFailure = false;
            isLoading = false; // the navigation in progress ended with the web view

            if (released != null) {
                try {
                    released.WebResourceRequested -= OnWebResourceRequested;
                    released.NavigationStarting -= OnNavigationStarting;
                    released.FrameNavigationStarting -= OnFrameNavigationStarting;
                    released.ContentLoading -= OnContentLoading;
                    released.NavigationCompleted -= OnNavigationCompleted;
                    released.DocumentTitleChanged -= OnDocumentTitleChanged;
                    released.SourceChanged -= OnSourceChanged;
                    released.HistoryChanged -= OnHistoryChanged;
                    released.NewWindowRequested -= OnNewWindowRequested;
                    released.DownloadStarting -= OnDownloadStarting;
                    released.ProcessFailed -= OnProcessFailed;
                    released.WebMessageReceived -= OnWebMessageReceived;
                    released.ScriptDialogOpening -= OnScriptDialogOpening;
                    released.BasicAuthenticationRequested -= OnBasicAuthenticationRequested;
                    released.ServerCertificateErrorDetected -= OnServerCertificateErrorDetected;
                    released.Stop();
                } catch (Exception e) when (IsEndedBrowserError(e)) {
                    NativeTrace.Write("releasing the web view failed (its browser process ended): " + e.Message);
                }
            }

            if (closed != null) {
                try {
                    closed.MoveFocusRequested -= OnMoveFocusRequested;
                    closed.Close();
                } catch (Exception e) when (IsEndedBrowserError(e)) {
                    NativeTrace.Write("closing the controller failed (its browser process ended): " + e.Message);
                }
            }
        }

        public void Dispose() {
            if (disposed) {
                return;
            }
            disposed = true;
            isInitialized = false;
            CancelFetches();

            ReleaseController();

            if (hostWindow != IntPtr.Zero) {
                Win32.DestroyWindow(hostWindow);
                hostWindow = IntPtr.Zero;
            }
        }
    }
}
