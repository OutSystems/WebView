# Native web view (WKWebView on macOS, WebView2 on Windows)

Reference of how `WebViewControl.Avalonia` renders with the **operating system's web view** (WKWebView on macOS, WebView2 on Windows) instead of a
bundled Chromium (CefGlue), and of the problems found while running real applications on top of it.

> Status: macOS (ARM64 and x64) and Windows (WebView2) work with the sample and with a large application on top of it. **WPF is implemented and
> compiles, but has not been run.** See [Status and open items](#9-status-and-open-items).

---

## Contents

1. [Why and results](#1-why-and-results)
2. [Architecture](#2-architecture)
3. [Project layout](#3-project-layout)
4. [How it works](#4-how-it-works)
5. [Settings and features: mapping to WKWebView](#5-settings-and-features-mapping-to-wkwebview)
6. [Problems found and how they were fixed](#6-problems-found-and-how-they-were-fixed)
7. [Differences to the CefGlue based control (limitations)](#7-differences-to-the-cefglue-based-control-limitations)
8. [Diagnostics](#8-diagnostics)
9. [Status and open items](#9-status-and-open-items)
10. [Notes for applications that host the control](#10-notes-for-applications-that-host-the-control)
11. [Building, testing and running](#11-building-testing-and-running)

---

## 1. Why and results

The goal was to stop bundling Chromium (about 300 MB of binaries per platform) and to use what the OS already ships.

| | CefGlue (before) | Native WKWebView (now) |
|---|---|---|
| Sample build output (macOS ARM64, Debug) | 670 MB | 123 MB |
| Sample running: total RSS of all its processes | ~1,013 MB (7 processes) | ~326 MB (5 processes) |

* Sizes: `du -sh SampleWebView.Avalonia/bin/ARM64/Debug/net8.0`, from a clean build, before and after. `libcef.dylib` alone was 169 MB and
  `CefGlueBrowserProcess` 101 MB; the remaining 123 MB is Avalonia's own native libraries and the app.
* Memory: summed `ps` RSS 25 s after launch. For CEF it is the process tree; for WKWebView the `com.apple.WebKit.*` processes that
  appeared after launch were added. RSS double counts shared pages, but the same method was used on both sides.

---

## 2. Architecture

The public API is the one the CefGlue based control had (`namespace WebViewControl`, same type names), implemented on top of the native web view of each OS,
so applications that used the previous package keep compiling.

```
Application
        |
WebViewControl.Avalonia  (WebViewControl.Wpf compiles the same sources)
   |-- WebView (Avalonia Control)    public API: events, JS execution, object binding, resources, ...
   |-- NativeBrowserHost             NativeControlHost that hosts the native view inside an Avalonia window
   |-- INativeBrowser                one implementation per OS
   |      |-- MacBrowser             WKWebView, driven through the Objective-C runtime (no native shim, no NuGet package)
   |      '-- WinBrowser             WebView2 (Microsoft.Web.WebView2.Core)
   '-- Resources/NativeBridge.js     JS side of the native <-> JS bridge, injected in every document
```

Key design decisions:

* **No native library and no NuGet package for macOS.** WKWebView is driven from C# through the Objective-C runtime
  (`objc_msgSend`, runtime-registered classes, blocks). WebKit is `dlopen`ed on first use.
* **Backend seam (`INativeBrowser` / `INativeBrowserOwner`)**: `WebView` does not know which web view it drives.
* **One bridge script for all backends**: `NativeBridge.js` talks to `webkit.messageHandlers` (WKWebView) or `chrome.webview` (WebView2).

---

## 3. Project layout

| Path | Role |
|---|---|
| `WebViewControl.Avalonia/` | The control and everything shared (`net8.0`; the only package dependencies are `Avalonia` and `Microsoft.Web.WebView2`). |
| `WebViewControl.Wpf/` | The WPF control. It compiles `WebViewControl.Avalonia/**/*.cs` by glob and hosts the WebView2 backend in an `HwndHost`. |
| `SampleWebView.Avalonia/` | Sample application. |
| `tests/Tests.WebView/` | NUnit tests (see [11](#11-building-testing-and-running)). |
| `tests/TabSwitchRepro/` | Manual repro (tabs that host web views, with the native trace). |

Inside `WebViewControl.Avalonia/`:

| Path | Role |
|---|---|
| `WebView.cs` | Core of the public `WebView` control: lifecycle, properties/settings, navigation, dispose. Implements `INativeBrowserOwner`. |
| `WebView.Scripts.cs` | Script queue and execution (`ExecuteScript*`, `EvaluateScript*`), JS to .NET object binding (`RegisterJavascriptObject`), messages from the page, JS context lifecycle, `WaitForResult` (synchronous wait). |
| `WebView.Callbacks.cs` | Resource pipeline (`BeforeResourceLoad`, embedded resources, redirects), navigation callbacks, popups, dialogs, authentication, certificate errors. |
| `WebView.Avalonia.cs`, `BaseControl.cs` | Avalonia specifics: `Address` property, focus, UI thread helpers, `InitializeBrowser` (preload). |
| `WebView.JavascriptException.cs`, `WebViewExtensions.cs` | `WebView.JavascriptException`, `IsMainFrame`. |
| `Api/` | Public types without any CEF dependency: `ResourceHandler`, `Request`, `ResourceType`, `EditCommands`, `JavascriptSerializer`, delegates. |
| `ResourceUrl.cs`, `ResourcesManager*.cs`, `GlobalSettings.cs`, `ProxyAuthentication.cs`, `RenderProcessTerminatedException.cs`, ... | The rest of the public API. |
| `Native/INativeBrowser.cs` | The backend contract: `INativeBrowser`, `INativeBrowserOwner`, `ResourceRequest`, `ResourceResponse` (including `ReadContent`). |
| `Native/NativeBrowserHost.cs`, `Native/NativeBrowserFactory*.cs` | `NativeControlHost` that creates/destroys the native view and reports the host size; the backend chosen per OS (others throw `PlatformNotSupportedException`). |
| `Native/NativeJson.cs`, `Native/NativeObject.cs` | JSON conversion and reflection-based dispatch of the calls coming from JavaScript. |
| `Native/BridgeMessageFilter.cs`, `Native/OnceOnly.cs` | Pure decisions about which bridge messages are accepted; exactly-once completion of deferrals, blocks and resource requests. |
| `Native/NativeBridgeScript.cs` | Loads `Resources/NativeBridge.js` (embedded resource). |
| `Native/NativeBackground.cs`, `Native/NativeResponseHeaders.cs`, `Native/UIThread.cs` | Background color rule, response headers (CORS), UI thread helper. |
| `Native/NativeTrace.cs`, `Native/NativeWatchdog.cs` | Diagnostics (see [8](#8-diagnostics)). |
| `Mac/Objc.cs` | Objective-C runtime interop: `objc_msgSend` overloads, `NSString`/`NSData`/`NSDictionary` helpers, runtime class builder, block invocation. |
| `Mac/MacBridgeClass.cs` | The Objective-C class registered at runtime. One instance per web view is the `WKURLSchemeHandler`, `WKScriptMessageHandler`, `WKNavigationDelegate` and `WKUIDelegate`. |
| `Mac/MacWebViewClass.cs` | The `WKWebView` subclass (reports the drags that enter the view). |
| `Mac/MacBrowser.cs` | `INativeBrowser` implementation: creates and configures the `WKWebView`, scheme tasks, navigation, dev tools, hosting/parking. |
| `Mac/MacEventLoop.cs`, `Mac/FileAcceptFilter.cs` | Nested `NSApplication` event loop slice used by synchronous waits; the `accept` filter of file dialogs. |
| `Windows/WinBrowser.cs`, `Windows/Win32.cs`, `Windows/WinEventLoop.cs` | WebView2 backend, the Win32 interop (child/parking windows) and the nested message loop for synchronous waits. |
| `Resources/NativeBridge.js` | The JS bridge (see [4.2](#42-the-javascript-bridge)). |
| `README.md` | Short summary of the project. |

`.gitignore` ignores `*.js` and has an exception for `Resources/NativeBridge.js`: the project cannot build without it, and it was once silently hidden from git.

A file used by both UI frameworks must not use Avalonia or WPF types; see `CLAUDE.md` for the rules that are easy to break.

---

## 4. How it works

### 4.1 Resources (`embedded://`, `custom://`, `local://`)

The three schemes are registered as `WKURLSchemeHandler`s (WKWebView cannot register `http`/`https`).
For each request `MacBrowser` creates a `MacResourceRequest` and `WebView` runs the same pipeline as before in a worker thread:

* `embedded://` : `ResourcesManager` lookup in the assemblies' embedded resources, then `BeforeResourceLoad`, then `ResourceLoadFailed` / unhandled
  exception when nothing responded (unless `IgnoreMissingResources`).
* `custom://` / `local://` : `BeforeResourceLoad` (applications serve their own content from it); `local://` also serves `LoadHtml`.
* The response (`ResourceResponse`) adds `Access-Control-Allow-*` headers (pages of one scheme are cross-origin to the others), appends
  `charset=utf-8` to text types, answers CORS preflights (`OPTIONS`) with 204 and unhandled requests with 404.
* **The content is always read from the start of the stream** (`ResourceResponse.ReadContent`, serialized with a lock): applications cache one
  stream per resource and serve it to every request, and the cef handler always read from position 0.
* `Redirect(url)`: WKWebView does not follow redirects of custom schemes, so the redirect is resolved natively: `http(s)` targets are fetched
  with `HttpClient`, other targets go through the pipeline again (max 10 hops). The page keeps the original URL.

### 4.2 The JavaScript bridge

`Resources/NativeBridge.js` is injected (`WKUserScript`, document start, in every frame, like WebView2) before any page script. It provides the contract
that page loaders already used:

* `cefglue.checkObjectBound(name)`: resolves when `window[name]` exists; otherwise asks native to bind it (and waits if the object is
  registered later). The name is kept for compatibility with the existing page code.
* `window[name].method(...args)`: a proxy created by `__rv.defineObject`; every call posts `{t:'call'}` and returns a promise.
  Methods are the public instance methods of the registered .NET object, with the first letter in lower case.
* Page to native messages (`t`): `ctx` (JS context ready), `call`, `bind`, `res` (result of a script run by native), `jserr`
  (uncaught error; unhandled promise rejections are not reported, as with cef, so the application's own handler is the only report), `console` (trace only), `f12`,
  `filedrag` (files are being dragged over the page, with their count; also from frames), `filedrop` (the dropped files, Windows only) and `fileAccept`
  (the accept attribute of the file input that was clicked, macOS only). Only the top document can call the registered objects: the native side ignores such
  messages from other frames (the check in the page is not enough, a frame can skip it).
* Native to page (`window.__rv`): `defineObject`, `undefineObject`, `bound`, `resolve`, `reject`, `reply`, `fail`,
  `setKeyboardDisabled`, `setContextMenuDisabled`, `setFileDialogsDisabled`, `setDeveloperKeysEnabled`, `setTrace`. The first three are applied in every frame
  (the top frame hands them down with `postMessage`).
* The benign `ResizeObserver loop ...` notice is **not** reported as an error (it is an `ErrorEvent` without an exception, repeats on
  every frame, and CEF never reported it).
* The bridge itself (the registered objects, the script results) only runs in the top frame; the script is injected in every frame because the input settings,
  the drag and drop fixes and the drag and drop diagnostics (trace only) are needed there.

### 4.3 Script execution

`WebView.Scripts.cs` queues scripts until the document's JS context exists (`ctx` message), batches the ones queued together and sends
them with `evaluateJavaScript` (no completion block). Each script is wrapped so that errors and results come back through the bridge:

* fire and forget (`ExecuteScript*`): errors become `UnhandledAsyncException` (`JavascriptException`, with the function name and a parsed
  stack for both V8 and JavaScriptCore formats).
* with result (`EvaluateScript<T>`): the script is the body of a function, promises are awaited, the result is serialized to JSON and
  deserialized with `System.Text.Json` (`null` becomes `default`, or an empty array for array types). Optional timeout.
* A new document (`didCommitNavigation`) invalidates the context: running evaluations complete with `default`,
  `JavascriptContextReleased`/`Created` are raised, registered objects are defined again.

### 4.4 .NET objects callable from JavaScript

`RegisterJavascriptObject(name, object, interceptCall)` (sync and `Task<object>` interceptor overloads, like before):

* Arguments arrive as a JSON array and are converted to the parameter types (`System.Text.Json`, case-insensitive property names, structs,
  enums as numbers or names, `params`, `object` parameters become `long`/`double`/`string`/`object[]`/`Dictionary`).
* Results are serialized to JSON (enums as numbers). `Task` results are awaited; exceptions reject the promise with the message.
* Calls go through `interceptCall` (an application can use it to run them on its own thread) and are tracked so that `Dispose` waits for the
  pending ones.

### 4.5 Threading and synchronous waits

* Every native call happens on the UI thread (`NSApplication` main thread == Avalonia UI thread). Callbacks coming from Objective-C are
  `[UnmanagedCallersOnly]` methods that catch every exception (a managed exception must never cross into Objective-C) and forward it to
  `UnhandledAsyncException`.
* WKWebView delivers **all** results through the UI thread. CEF delivered them on its own threads, so a sync wait could not deadlock there.
  Code that waits synchronously for a script result (generated callers do) is therefore handled by
  `WebView.WaitForResult`: on a background thread it waits normally; **on the UI thread it runs a nested `NSApplication` event loop**
  (`MacEventLoop.ProcessEvents`) until the result arrives (60 s timeout). Prefer the async variants.
* An application that runs its own code on a background thread must keep the UI thread free for results to arrive.

### 4.6 Hosting the native view in Avalonia

`NativeBrowserHost : NativeControlHost` creates the native view when it is attached to a window and returns it to Avalonia.
Three WebKit facts shaped this part (each one was measured, see [6](#6-problems-found-and-how-they-were-fixed)):

1. **WebKit does not render a view that is not visible**: not in a window, in a hidden ancestor, or with an empty frame. `visibilityState` is
   `hidden`, `requestAnimationFrame` never fires, timers are throttled and `ResizeObserver` is not delivered.
2. Page loaders commonly wait for a paint (`requestAnimationFrame`) before reporting that the view is loaded, and windows with `SizeToContent`
   (dialogs, tooltips) wait for the page to report its content size before they are shown.
3. Avalonia hides the native view of a host whose bounds are empty, and a host is empty until the page reports its size.

So `MacBrowser` implements this rule (`UpdateWebViewParent`):

* The `WKWebView` lives inside a **wrapper `NSView`** (`hostView`) that Avalonia hosts. Avalonia can size the wrapper freely (even 0x0).
* While the host is **not attached or has no size yet**, the `WKWebView` is **parked** in a tiny, transparent, click-through window at
  floating level in the middle of the screen (`parkingWindow`, 1x1 px, alpha 0, `ignoresMouseEvents`, all spaces/transient, not in the
  windows menu) and keeps the size it was preloaded with (`InitializeBrowser(w, h)`), so the page lays out, renders, and can report its size
  (this is what the CEF based control did implicitly).
* When the host gets a real size, the view moves into the wrapper and takes the host size; when the host becomes empty again or is detached
  it is parked again.

Measured placements (a 1x1 window is enough; a large window under another window is occluded and does not work; normal level is occluded by
the main window, floating level is not):

| Case | Result |
|---|---|
| Web view not in a window | `hidden`, 0 frames |
| Same view attached to a visible window | `visible`, ~60 frames/s |
| 1x1 window, alpha 0 or 0.01, behind or in front | `visible` |
| 1200x900 window under another window | `hidden` (occluded) |
| 1x1, floating level, screen center, under the main window | `visible` |
| 1x1, normal level, under the main window | `hidden` (occluded) |
| Preloaded view hosted in a `Popup` (empty host), **before** the wrapper/size rule | `hidden`, 0 frames, never "loaded" |
| Same, **after** | `visible`, ~60 frames/s, loaded; viewport follows the host size, back to the preload size when the host is empty |

### 4.7 Developer tools

`AllowDeveloperTools` sets `WKWebView.isInspectable` (Safari's Develop menu) **and** the private preference `_developerExtrasEnabled` on the
configuration **before** the view is created (the view works on a copy of the configuration, setting it afterwards has no effect).
`ShowDeveloperTools()` calls the private `_inspector.show`; WebKit attaches the inspector inside the view hierarchy (it shrinks the page), which
conflicts with the native host layout, so it is **detached into its own window** as soon as it becomes visible. F12 is detected by the bridge
(the native view receives key events directly) and toggles it. On a Mac keyboard F12 usually needs `fn`. Right-click "Inspect Element"
still attaches the inspector.

---

## 5. Settings and features: mapping to WKWebView

| Feature (WebViewControl API) | Implementation |
|---|---|
| `IsSecurityDisabled` | `WKPreferences._setWebSecurityEnabled:NO` at creation. Cross-origin `fetch`/XHR work without CORS, cross-origin images do not taint canvases. Must be set before the browser is created. |
| `AllowDeveloperTools`, `ShowDeveloperTools`, F12 | See [4.7](#47-developer-tools). `CloseDeveloperTools` calls `_inspector.close`. |
| `ZoomPercentage` | `WKWebView.pageZoom` (1 = 100%). |
| `Settings.UserAgent` | `customUserAgent`. |
| `Settings.BackgroundColor` | `underPageBackgroundColor` and, when not white, the view does not draw its own white background (`_setDrawsBackground:`), so no white flash shows before the first paint in a dark theme; the host view is painted with the color found around it (`SetHostBackgroundColor`). WebView2: `DefaultBackgroundColor`, and the host window is painted with the same color. The shared rule is `Native/NativeBackground.cs`. |
| `Settings.EnableVideoAutoplay` | `mediaTypesRequiringUserActionForPlayback = none`. |
| `Settings.PersistCache` / `CachePath` | `PersistCache`: default data store; otherwise one shared non-persistent store (so views with the same domain share local storage). `CachePath` is ignored. |
| `ProxyAuthentication` | Answered in `didReceiveAuthenticationChallenge` (basic/digest/NTLM...), cached for the session; not repeated when it was already rejected (no loops). |
| `IgnoreCertificateErrors` | Server trust challenge answered with the server's trust. |
| `DisableBuiltinContextMenus` | `contextmenu` is prevented inside the page. |
| `IsKeyboardInputDisabled` | The bridge swallows `keydown`/`keypress`/`keyup`. |
| `IsHistoryDisabled` | Back/forward navigations are cancelled in `decidePolicyForNavigationAction`. |
| `BeforeNavigate` | `decidePolicyForNavigationAction`. |
| `PopupOpening` | `createWebViewWithConfiguration` returns nil and raises the event (otherwise opens the browser). |
| `EditCommands` | `cut:`/`copy:`/`paste:`/`selectAll:` actions, `execCommand` for undo/redo/delete. |
| `Navigated`, `LoadFailed`, `TitleChanged`, `Address` | `didFinish`/`didFail*` delegates (cancelled loads are ignored). |
| `RenderProcess*Exception` | `webViewWebContentProcessDidTerminate` raises `RenderProcessCrashedException`. |

---

## 6. Problems found and how they were fixed

Chronological, with the way each one was verified.

| # | Symptom | Cause | Fix | Verified by |
|---|---|---|---|---|
| 1 | Developer tools did not open | `setInspectable:` only enables remote inspection. The local inspector needs the private `_developerExtrasEnabled` preference, set on the configuration **before** the view is created (`WKWebView.configuration` is a copy). Even then WebKit attaches the inspector inside the host and shrinks the page | Set both; detach the inspector into a window once visible | Window list showed a `_WKInspectorWindow` ("Web Inspector"); F12 path simulated in the page |
| 2 | Requests from `embedded://` pages to a server failed with the generic `Load failed` (icons, redirects missing) | `IsSecurityDisabled` was ignored; WebKit enforced CORS | Map it to `_setWebSecurityEnabled:NO`. Added tracing of failed `fetch`/XHR with their URL (WebKit does not say which) | Checks: fetch without CORS fails with security on, works with it off; canvas tainted / not tainted |
| 3 | Some icons empty (`200 image/png 0 bytes`) | An application cached one stream per image and served it to every request. The first request consumed it; the cef handler always seeked to 0, the new one read from the current position | `ResourceResponse.ReadContent`: seek to 0, serialized by a lock, dispose when asked | Check serving one cached non-`MemoryStream` stream to 6 concurrent requests: failed before (`0,5000,0,0,0,0`), passes now |
| 4 | `Error: root.getSelection is not a function` on every click/focus | Page code called `shadowRoot.getSelection()`, a Chromium-only extension | Fixed in the page code: fall back to the focused input/textarea of the shadow root, nested roots and `getComposedRanges`. Page code written for Chromium can use other Chromium-only APIs | Unit tests fail on the old code with the exact error, pass with the fix |
| 5 | `Error: ResizeObserver loop completed with undelivered notifications.` reported as a `JavascriptException`, ~45 times per second | Browsers dispatch it as an `ErrorEvent` with no exception; the bridge forwarded every `error` event | Ignore it when there is no `error` object (real errors still reported) | Real ResizeObserver loop in a harness: 45 reports before, 0 after; genuine error still reported |
| 6 | **The bridge fix was invisible to git** | `.gitignore` has `*.js`; `NativeBridge.js` (an embedded resource the project cannot build without) was never tracked. A clean clone would not build | `.gitignore` exception | `git status` shows the file |
| 7 | Tooltips never appeared; dialogs and other auto-sized windows did not show | See [4.6](#46-hosting-the-native-view-in-avalonia). A view that is not visible never renders, so a loader waiting for `requestAnimationFrame` never completes and the view is never reported as loaded. A preloaded view has no window; in a tooltip `Popup` the host is empty (12x12 popup, 0x0 host) and Avalonia hides it | Parking window + wrapper view + "host has a size" rule | The rendering experiments in 4.6 and a harness reproducing the tooltip popup on Avalonia 11.3.22: `hidden`/0 frames/never loaded before, `visible`/60 fps/loaded after |

### Findings that did not need a code change

* A page that reports a recurring error can drive an application into its own crash handling: report the same errors the cef based control did (see #5).
* During a normal start of a large application, trivial JS to .NET calls waited 3-11 s. They were all pending behind a modal frame of the application's own dispatcher (by design) and finished.
* The NUnit suite cannot run under `dotnet test` on macOS: Avalonia has to run on the main thread of the process, which the test host does not give. The suite runs with `dotnet run` ([11](#11-building-testing-and-running)).

---

## 7. Differences to the CefGlue based control (limitations)

* **Windows** uses WebView2, see `WebViewControl.Avalonia/README.md` (WebView2 specifics).
* **x64 Macs**: the code path differs (`objc_msgSend_stret` for struct returns); it was verified on an x64 Mac.
* **`ExternalResourceRequested` never fires**: `http(s)` cannot be intercepted by WKWebView. Anything the application serves for external URLs
  must use a custom scheme. `http(s)` resources still load from the network (see [10.3](#103-https-resources-the-application-served-itself)).
* **Request headers cannot be changed** (`SetHeader*` only change the copy handlers see). **Redirects** are resolved natively ([4.1](#41-resources-embedded-custom-local)).
* **Drag events**: macOS reports the full paths and the text when the drag enters; Windows only reports the files, with empty paths until they are dropped.
  **Downloads events are not raised** (they are marked obsolete).
* **Scripts in frames** (`EvaluateScript*`, `ExecuteScript*`, `...InFrame`) throw `NotSupportedException` for any frame other than the main frame; the cef based control ran them in the named frame.
* **JavaScript dialogs** (`alert/confirm/prompt`) are dismissed unless something subscribes to the (internal) `JavacriptDialogShown` event.
* **Synchronous waits on the UI thread** pump a nested event loop ([4.5](#45-threading-and-synchronous-waits)).
* **Keyboard events** go straight to the native view (they do not pass through Avalonia).
* **`OsrEnabled`, `LogFile`, `EnableErrorLogOnly` and `CommandLineSwitches`** are accepted and ignored on macOS; on Windows only `OsrEnabled`, `LogFile` and `EnableErrorLogOnly`
  are ignored (`CommandLineSwitches` and `CachePath` are applied). `CachePath` is ignored on macOS.
* **Right-click "Inspect Element"** attaches the inspector inside the view.
* The engine is Safari's WebKit: expect rare CSS/JS differences, and the engine version follows the OS. Two examples found: shadow-root selection,
  ResizeObserver notices. Another one: WebKit of Safari 18 (macOS 15) does not set `relatedTarget` on `dragleave`, so page code that tells a drag leaving the
  window from a drag moving between elements by a null `relatedTarget` clears its drag state on every `dragleave` (seen as a missing drag ghost on macOS 15). Such code has to look at the pointer position too.
* Authenticating **proxies** use the same authentication path as servers; only server authentication was verified.

---

## 8. Diagnostics

Set `WEBVIEW_NATIVE_TRACE=1` (stderr). Every line is prefixed with the thread (`[UI]` or `[thread N]`):

* resource requests and responses (status, type, size), requests cancelled by the page;
* every message from the page, including `jserr` and page `console` output; failed `fetch`/XHR with their URL;
* authentication challenges, parking of web views;
* **window dump every 4 s**: each window (title, class, visible, key, frame) and, for visible windows, the view hierarchy down to the `WKWebView`
  (frame, hidden, URL, loading), which is how the "hidden ancestor" problem was found;
* **watchdog** (own thread): any JS to .NET call or script evaluation pending for more than 3 s, with the name of the call and whether the UI
  thread is responsive, and a line when it finishes. Quiet for quick calls.

---

## 9. Status and open items

* **macOS (ARM64 and x64)**: verified end to end (sample and a large application), including tabs, dialogs, tooltips and drag and drop.
* **Windows (WebView2)**: implemented in `Windows/`, reusing `NativeBridge.js`, the resource pipeline, the object binding and the script queue. `Microsoft.Web.WebView2` is always referenced and the backend always
  compiled: a package is shared by macOS and Windows (same id per platform, e.g. -ARM64), and one built on macOS without the backend fails on Windows with `PlatformNotSupportedException`.
  **Verified on Windows with the Avalonia control.** It was written on a Mac first, so Windows specifics worth re-checking after changes are the sample, tooltips/dialog sizing (parking window),
  synchronous waits on the UI thread, keyboard focus when clicking from the web view to an Avalonia control, auth, certificate errors and popups.
* **WPF** (`WebViewControl.Wpf`): the same WebView2 backend, with the shared sources compiled by glob and an `HwndHost` as the native host. **Compiled only, never run.** Everything else of the backend is verified through the Avalonia control.
* **CEF is removed**: the CefGlue based project was deleted. The JS contract name `cefglue.checkObjectBound` is kept because existing page loaders use it.
* **Packaging/versioning**: the packages are `WebViewControl-Avalonia[-ARM64]` and `WebViewControl-WPF[-ARM64]`, at the `Version` of `Directory.Build.props`. NuGet caches by version, so a rebuilt package with the
  same version needs the cached folders of the consuming repository's `packages/<id>/<version>` deleted before restoring.
* The live-browser test suites target Windows; see [11](#11-building-testing-and-running).

---

## 10. Notes for applications that host the control

### 10.1 Threads

JS to .NET calls reach the .NET object on a worker thread and go through `interceptCall`, so an application can run them on its own dispatcher thread; results go back through the UI thread ([4.5](#45-threading-and-synchronous-waits)).
A page error that an application treats as fatal turns into its crash handling; see the findings in [6](#6-problems-found-and-how-they-were-fixed).

### 10.2 Windows with `SizeToContent`

A window with `SizeToContent` is only shown after its page reports its size, so the page must be allowed to render while it has no window ([4.6](#46-hosting-the-native-view-in-avalonia)).
Test with the Avalonia version of the application when hosting behaviour matters (the library compiles against 11.0.10; applications may use a newer one).

### 10.3 `http(s)` resources the application served itself

`ExternalResourceRequested` served `http(s)` URLs from the application, and that event never fires here, so such URLs go to the network. An application that needs the previous behaviour for content that is
not published (for example resources added or changed locally) has to serve it through a custom scheme: a `<base>` with a custom scheme whose **host** identifies the page (root relative URLs such as `/App/x.png`
replace the whole base path, so the path cannot carry it), answered from `CustomResourceRequested`, falling back to the server for what it does not have. Resource paths are case sensitive with both controls.

### 10.4 Debug hot reload

A dev server URL that the application serves through `ResourceHandler.Redirect` keeps working: the redirect is resolved natively.

---

## 11. Building, testing and running

```bash
dotnet build WebViewControl.Avalonia/WebViewControl.Avalonia.csproj -c Debug
dotnet build SampleWebView.Avalonia/SampleWebView.Avalonia.csproj -p:Platform=ARM64 -c Debug
WEBVIEW_NATIVE_TRACE=1 dotnet SampleWebView.Avalonia/bin/ARM64/Debug/net8.0/SampleWebView.Avalonia.dll

# the unit tests that need no browser
dotnet build tests/Tests.WebView/Tests.WebView.csproj
dotnet test tests/Tests.WebView/Tests.WebView.csproj --no-build --filter "FullyQualifiedName~BridgeMessageFilterTests|FullyQualifiedName~OnceOnlyTests|FullyQualifiedName~FileAcceptFilterTests|FullyQualifiedName~ResourceHandlerTests|FullyQualifiedName~MacResourceTypeTests|FullyQualifiedName~MacObjcTests|FullyQualifiedName~NativeRuntimeVersionTests|FullyQualifiedName~WinBrowserArgumentsTests"

# the live-browser suites on macOS (Avalonia on the main thread, the tests in another one)
dotnet run --project tests/Tests.WebView -- --where "class == Tests.WebView.LoadTests"

# pack (GeneratePackageOnBuild) into ./nuget
dotnet build WebViewControl.Avalonia/WebViewControl.Avalonia.csproj -p:Platform=ARM64 -c ReleaseAvalonia
```

* The live-browser suites on Windows run with `dotnet test`; the build agent needs the WebView2 Runtime (`tests/Tests.WebView/scripts/install-webview2-runtime.ps1`).
* `tests/TabSwitchRepro` is a manual end to end repro: `WEBVIEW_NATIVE_TRACE=1 dotnet run --project tests/TabSwitchRepro` (a page that logs more than one size was resized by the host).
* After repacking a package with the same version, delete the cached `webviewcontrol-avalonia-arm64/<version>` folder from the consuming repository's `packages/` folder before restoring.
