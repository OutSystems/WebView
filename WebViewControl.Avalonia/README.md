# WebViewControl.Avalonia (native web view)

Avalonia `WebView` control that renders using the **web view of the operating system**, instead of bundling Chromium (CEF was removed):

| OS      | Engine      | Status |
|---------|-------------|--------|
| macOS   | `WKWebView` | supported. Verified on ARM64 and x64 |
| Windows | `WebView2`  | supported (`Windows/WinBrowser.cs`, Evergreen WebView2 Runtime required). Verified with the Avalonia control |
| Linux   | -           | not supported |

It exposes the same API (same `WebViewControl` namespace and type names) as the CefGlue based `WebViewControl-Avalonia` package it replaces, so applications
that used that package keep compiling (a few members changed, see *Differences to the CefGlue based control* below).

## Why

|                                   | CefGlue (before) | Native (now) |
|-----------------------------------|------------------|--------------|
| Sample build output (macOS ARM64, Debug) | 670 MB    | 123 MB       |
| Memory of the running sample (RSS, all processes) | ~1,013 MB (7 processes) | ~326 MB (5 processes) |

The web engine ships with the operating system, so it is neither bundled nor loaded once per application.

## How it works

```
WebView (public API, Avalonia Control)
   ├── NativeBrowserHost : NativeControlHost       hosts the native view inside the Avalonia window
   └── INativeBrowser                              one implementation per operating system
        ├── MacBrowser                             WKWebView, driven through the Objective-C runtime (no native shim library)
        └── WinBrowser                             WebView2 (Microsoft.Web.WebView2.Core), hosted in a child HWND of the Avalonia window
```

* **Resources**: `embedded://`, `custom://` and `local://` are registered as `WKURLSchemeHandler`s. Requests go through the same
  `BeforeResourceLoad` / `ResourceHandler` pipeline as before.
* **JavaScript -> .NET**: `Resources/NativeBridge.js` is injected in every document (before any page script). It provides the `cefglue.checkObjectBound`
  contract and the `window[name]` proxies of the objects registered with `RegisterJavascriptObject`. Calls are posted to a `WKScriptMessageHandler`
  and always return promises.
* **.NET -> JavaScript**: scripts are queued until the document's javascript context exists, sent in batches with `evaluateJavaScript`, and results
  (or errors, as `JavascriptException`) are posted back through the same bridge. Promises returned by scripts are awaited.
* **Threading**: all native calls happen in the UI thread. Objective-C classes (the delegate/handler object) are registered at runtime.

## Differences to the CefGlue based control

Things that behave differently or are not available (yet):

* **Synchronous waits on the UI thread**: the scripts are sent, and their results delivered, through the UI thread (both web views require it), so blocking
  the UI thread on an evaluation (`EvaluateScript(...).Result`, `.Wait()`) never gets the result: it ends with the timeout of the evaluation. `await` it instead.
  The synchronous waits of the libraries built on this control (`ExecutionEngine.EvaluateMethod<T>`, generated for methods returning values) go through
  `WebView.WaitForResult`, which runs a nested application event loop while waiting: everything else (input, timers, other commands) is processed meanwhile,
  so prefer the async variants. A wait whose view is disposed meanwhile throws `ObjectDisposedException`.
* **macOS:** `BeforeResourceLoad` is not raised for `http(s)` requests: they cannot be intercepted by WKWebView (so ReactView's `ExternalResourceRequested` never fires).
  Content that the application needs to serve itself must use one of the custom schemes (e.g. `CustomResourceRequested`).
* `IsSecurityDisabled`: on Windows the `http(s)` fonts and stylesheets of other origins are fetched by the control and served with `Access-Control-Allow-Origin: *`
  (the same origin policy of the browser stays on; frames, scripts and `fetch`/XHR of the page are not changed). On macOS it has no effect: WKWebView cannot intercept `http(s)` requests to add the header, and turning
  the same origin policy off (WebKit's private `_setWebSecurityEnabled:`, which this control no longer calls) lets a frame of another origin reach `window.top` and call the
  registered objects. A page that needs a cross origin request must get the CORS header from the server. ReactView sets it on all its views. It is read for each request (see below). Such cross origin requests fail on macOS (WebKit's generic `Load failed` error).
* `ResourceHandler.Redirect` to an `http(s)` url: WebView2 is answered a redirect (302) and loads the target itself (its cookies, its proxy, the origin
  of the target). WKWebView does not follow redirects of custom schemes, so there the target is fetched (`HttpClient`, with the `ProxyAuthentication`
  of the view and its certificate policy, without its cookies) and served in place of the requested url, which the page keeps; a target that answers an
  error status is a failed request, its content is not served. Other targets (embedded, custom...) go through the resources pipeline again on both.
* Request headers cannot be changed (`SetHeader*` only changes the copy seen by handlers).
* `ProxyAuthentication` is provided to the http authentication challenges (as the cef based control did) and cached for the session, so it is shared by
  all the views. Verified with server authentication; authenticating *proxies* use the same path but were not verified. `IgnoreCertificateErrors` accepts untrusted server certificates.
* **Drag of files/text** (`FilesDragging`, `TextDragging`, internal events): on macOS the full paths and the text are reported when the drag enters. On
  Windows only the files are reported (a page cannot read their paths before the drop): the paths are empty when the drag enters and are filled in when
  the files are dropped. Only the frames of the application (its own schemes) or with the origin of the top document can report drags and drops.
  **Downloads** are not supported: on Windows every download is cancelled (nothing is written to the Downloads folder), WKWebView does not start them,
  and the downloads events are never raised (they are marked obsolete).
* **Scripts in frames**: scripts only run in the main frame. `EvaluateScript*`, `ExecuteScript*` and the `...InFrame` methods throw `NotSupportedException`
  for any other frame name (the cef based control could run them in a named frame); `LoadUrl` in a frame throws too.
* **Resource types**: `ResourceRequest.ResourceType` is always set on Windows; on macOS it is taken from the fetch metadata of the request when WebKit sends it,
  and is `Unknown` otherwise.
* JavaScript dialogs (`alert`/`confirm`/`prompt`) are dismissed unless something subscribes to the (internal) `JavacriptDialogShown` event.
  The confirmation of leaving a page (`beforeunload`) is never shown nor raised: the page is left, on both.
* **`BeforeNavigate`** reports `Request.Method` as `GET` for every navigation on Windows (WebView2 does not tell the method); macOS reports the real one.
* Keyboard events go directly to the native view (they do not pass through Avalonia). While keyboard input is disabled (`IsKeyboardInputDisabled`) the page discards them.
* `GlobalSettings`: `OsrEnabled`, `LogFile` and `EnableErrorLogOnly` were removed (the native web views always render on screen and have no log file: see `WEBVIEW_NATIVE_TRACE`). On macOS the command line switches and `CachePath` are ignored (WKWebView controls
  its storage location; with `PersistCache = false` a non persistent store shared by all the views is used); on Windows the switches are passed to the browser process and `CachePath` is the user data folder (see below).
* The values exchanged with javascript are plain json (`System.Text.Json`), without the markers and references of the CefGlue based control: a `DateTime` arrives as its
  ISO text and a `byte[]` as Base64 text (not a `Date` / `Uint8Array`), a `Date` returned by `EvaluateScript<object>` is a string, an object that is referenced twice
  is sent twice, and a back reference (a parent link) is `null`. Send dates as epoch numbers (as the Studio views do) and convert them in the page.
* `Settings.UserAgent` and `EnableVideoAutoplay` are applied on a best-effort basis (not covered by checks); `ZoomPercentage` maps to `WKWebView.pageZoom` on macOS.
  `BackgroundColor` is what a view shows until its page paints its first frame: on macOS a view with another color than white does not draw its own white background and its host is painted with
  the color found around it, on Windows it is the `DefaultBackgroundColor` of WebView2 and the color of the host window (see `Native/NativeBackground.cs`).
* Content is Safari's WebKit instead of Chromium: expect (rare) rendering/CSS/JS differences, and that the engine version follows the operating system.

## Developer tools

`AllowDeveloperTools` / `ShowDeveloperTools()` use WebKit's (private) inspector API, and open the Web Inspector in its **own window**
(by default WebKit attaches it inside the view, which conflicts with the layout of the native control host). F12 toggles it when `AllowDeveloperTools`
is set (on a Mac keyboard that usually requires holding `fn`). Right-click "Inspect Element" attaches the inspector inside the view: prefer `F12`/`ShowDeveloperTools()`.
The page is also inspectable from Safari's *Develop* menu.

## Diagnostics

Set the `WEBVIEW_NATIVE_TRACE=1` environment variable to write the bridge traffic (resource requests and responses, messages from the page,
page console output, failed `fetch`/XHR requests with their url, unhandled async exceptions) to the standard error.

## Remote debugging (CDP, Windows only)

The `WebViewControl-Avalonia-RemoteDebugSupport` and `WebViewControl-WPF-RemoteDebugSupport` packages (configuration `ReleaseAvaloniaRemoteDebugSupport`, which defines `REMOTE_DEBUG_SUPPORT`) read the
`WEBVIEW_REMOTE_DEBUGGING_PORT` environment variable and pass `--remote-debugging-port` to WebView2, so a Chrome DevTools Protocol client (Edge, Chrome, the Chrome debugger adapter...) can attach
at `http://localhost:<port>`. Every browser process has its own port, and the views ignoring certificate
errors get their own browser process: the port is used as is for the plain views and +1 for the ones ignoring certificate errors (the `WEBVIEW_NATIVE_TRACE=1` trace prints the
port of each one). A `remote-debugging-port` switch added with `GlobalSettings.AddCommandLineSwitch` takes precedence. Not available on macOS: WKWebView has no CDP (use Safari's Web Inspector).
Written for WebView2, not yet run on Windows.

## WebView2 (Windows) specifics

* The backend is always compiled (`EnableWebView2`, see the root README), so a package built on macOS also runs on Windows. It uses only `Microsoft.Web.WebView2.Core`.
* `embedded://`, `custom://` and `local://` are registered as custom schemes of the WebView2 environment and served through `WebResourceRequested`
  (same pipeline and CORS headers as macOS). A redirect to an `http(s)` url is answered with a 302 that WebView2 follows itself, unlike on macOS
  (see `ResourceHandler.Redirect` above).
* `IsSecurityDisabled` is read for each request: an `http(s)` font or stylesheet that the application did not serve is fetched by the control (system proxy, no cookies,
  30 s timeout) and answered with `Access-Control-Allow-Origin: *`; if the fetch fails the browser loads it itself. Frames cannot be told apart from the main document
  in WebView2, so they are not handled. The views that set `IgnoreCertificateErrors` (whose decisions WebView2 remembers per profile) get their own environment and
  user data folder (suffixed `-nocertcheck`), so they do not affect the other views. The value is read when the view is created.
  `GlobalSettings.AddCommandLineSwitch` switches are passed to the browser process. With `PersistCache = false`, `CachePath` is the user data folder: it is deleted on exit
  (what is still locked then is deleted by the next run, for the folders with the generated name only). With `PersistCache = true` the folder is
  `%LOCALAPPDATA%\WebViewControl\<application>` and `CachePath` is not used.
* In WPF all the web views have to be created in the same UI thread (a view created in another one is refused).
* Views are created before being hosted: until the host has a size they are kept in an invisible, off-screen window so the page still renders.
* `CloseDeveloperTools()` does nothing (WebView2 cannot close its DevTools window); F12 and `ShowDeveloperTools()` open it.
* Unlike WebKit, WebView2 offers the requests for `http(s)` to `BeforeResourceLoad`; the ones the application does not serve go to the network.
* Basic authentication challenges cannot be told apart from proxy ones (`isProxy` is always false); wrong credentials are not retried.

## WPF

`WebViewControl.Wpf` shares these sources and the WebView2 backend (hosted in an `HwndHost`, so the usual HWND "airspace" limits apply: nothing can be drawn over the web view). It is built on Windows (or on macOS with `-p:EnableWindowsTargeting=true`) and has not been run yet (the WebView2 backend it uses is the one verified with the Avalonia control).
