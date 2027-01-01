# WebView

.NET control that embeds the web view the OS already ships: WebView2 on Windows, WKWebView on macOS (no Chromium bundled). Avalonia and WPF controls
share the same sources. See `README.md`, `WebViewControl.Avalonia/README.md` and `docs/NativeWebView.md` (the design).

## Layout

- `WebViewControl.Avalonia/`: the control and everything shared. `Mac/` (WKWebView through Objective-C P/Invoke), `Windows/` (WebView2), `Native/` (the
  `INativeBrowser` / `INativeBrowserOwner` seam, helpers), `Resources/NativeBridge.js` (injected in every frame of every document).
- `WebViewControl.Wpf/`: the WPF control. It compiles `WebViewControl.Avalonia/**/*.cs` by glob (see the csproj) and defines `WPF;WEBVIEW2`.
- `SampleWebView.Avalonia/`: the sample app. `tests/Tests.WebView/`: NUnit tests (they reference the Avalonia project only).

## Build and test

```bash
dotnet build WebViewControl.Avalonia/WebViewControl.Avalonia.csproj -c Debug
dotnet build WebViewControl.Wpf/WebViewControl.Wpf.csproj -c Debug -p:EnableWindowsTargeting=true   # WPF builds on macOS only with this
dotnet build tests/Tests.WebView/Tests.WebView.csproj
dotnet test tests/Tests.WebView/Tests.WebView.csproj --no-build --filter "FullyQualifiedName~BridgeMessageFilterTests|FullyQualifiedName~OnceOnlyTests|FullyQualifiedName~FileAcceptFilterTests|FullyQualifiedName~ResourceHandlerTests|FullyQualifiedName~MacResourceTypeTests|FullyQualifiedName~MacObjcTests|FullyQualifiedName~NativeRuntimeVersionTests|FullyQualifiedName~WinBrowserArgumentsTests|FullyQualifiedName~KeyedTaskCacheTests|FullyQualifiedName~NativeResponseHeadersTests|FullyQualifiedName~NativeJsonTests|FullyQualifiedName~UrlHelperTests|FullyQualifiedName~MacBrowserBridgeTests|FullyQualifiedName~AssemblyCacheTests|FullyQualifiedName~CorsResourceFetcherTests|FullyQualifiedName~NativeObjectTests|FullyQualifiedName~SerializationTests|FullyQualifiedName~StackParsingTests"
```

- The WebView2 backend is always compiled, whatever the OS of the build (`-p:EnableWebView2=false` builds without it).
- The live-browser suites (`CommonTests`, `JavascriptEvaluation`, `LoadTests`, `RequestInterception`, `ResourcesLoading`, `IsolatedJavascriptEvaluation`...) need Avalonia with a real window.
  - **macOS:** Avalonia has to run in the main thread of the process, which the test host of `dotnet test` does not give (there these tests are skipped, with a message). Run them with
    `dotnet run --project tests/Tests.WebView` (NUnitLite arguments go after `--`, for example `-- --where "class == Tests.WebView.LoadTests"`): `Program.cs` starts Avalonia in the
    main thread and runs the tests in another one. The whole suite takes a few seconds.
  - **Windows:** `dotnet test` (the tests start Avalonia in their own thread; `win-x64;win-arm64`). The WPF control has only been compiled, never run: say so instead of claiming it works.
  - The Windows build agent has no WebView2 Runtime: run `tests/Tests.WebView/scripts/install-webview2-runtime.ps1` (from the repository root) in a pipeline step before the tests. It downloads a **pinned** Fixed Version runtime (the one of the `Microsoft.Web.WebView2` package in `Directory.Packages.props`: update the script when the package changes) and sets `WEBVIEW2_BROWSER_EXECUTABLE_FOLDER`; cache its `-Destination` folder to avoid the 300 MB download.
  - A view that cannot be created fails the test with the reason after 40 seconds (`WebViewTestBase`), not with the 60 second timeout of the run.
- No CI configuration is in the repository.

## Rules that are easy to break

- **A file used by both UI frameworks must not use Avalonia or WPF types.** The WPF project compiles the whole Avalonia folder except what it excludes by hand
  (`Mac/**`, `BaseControl.cs`, `WebView.Avalonia.cs`, `ResourcesManager.Avalonia.cs`, `AssemblyLoader.NETCore.cs` (WPF has its own `AssemblyLoader.Wpf.cs`, with `Assembly.LoadFile`), `Native/NativeBrowserHost.cs`, `Properties/**`). A new framework-specific file has to
  be added to that list. Framework differences go in the `WebView.Avalonia.cs` / `WebView.Wpf.cs` partials (for example the `ForwardExceptionExtra` hook), not in `#if WPF`
  in shared files (`Native/UIThread.cs` is the one exception; a backend that only one framework has, like macOS, is selected in that project's `NativeBrowserFactory.*.cs` partial, which the other project excludes). Check both projects after a shared change.
- **The page is not trusted.** The check in `NativeBridge.js` that only the top frame is bridged is not security: a frame can skip it. The native side decides
  (`Mac/MacBridgeClass.cs` checks the frame and that the body is an `NSString`; `Windows/WinBrowser.cs` checks the origin; `Native/BridgeMessageFilter.cs` holds the pure decisions
  and has unit tests). Never send an Objective-C selector to an object that comes from the page without checking its class first: an unrecognized selector ends the process.
- **Frame settings** (keyboard, context menu, file dialogs) are applied in every frame by the first block of `NativeBridge.js`; the top frame hands them down with `postMessage`.
  The bridge itself (registered objects, script results) only runs in the top frame.
- **Completions run once.** A deferral, an Objective-C completion block or a resource request must be completed exactly once, whatever the handler of the application
  does (use `Native/OnceOnly.cs`). After the view is disposed, a WebView2 deferral or resource request is not touched any more, but a WebKit
  completion block (navigation and UI delegates, dialogs) is still called once: WebKit requires it, and the page stays blocked without it.
- **Windows environments.** One WebView2 environment (browser process and user data folder) exists per value of "ignore certificate
  errors" (folder suffix `-nocertcheck`): it is decided when the view is created. `--disable-web-security` is never passed (`IsSecurityDisabled` adds CORS headers, see `Native/CorsResourceFetcher.cs`). A failed environment must not be cached.
- **Scripts only run in the main frame.** The `EvaluateScript*`, `ExecuteScript*` and `...InFrame` methods throw `NotSupportedException` for a named frame.
- **WPF supports one UI thread at a time** (`UIThread.Capture` refuses a view created in another UI thread while the dispatcher it captured runs; once that
  dispatcher shuts down, the next view captures its own).
- Disposal: abort the pending scripts as soon as it starts (`InnerDispose`), or a pending call that awaits a script never ends.

- **`internal` members are used from other repositories.** `InternalsVisibleTo` (see `Properties/AssemblyInfo.cs`) grants other assemblies access, for example to `WebView.InitializeBrowser`.
  "No caller in this repository" does not mean unused: check who the `InternalsVisibleTo` assemblies are, and search their repositories, before removing or renaming
  an internal member, or the failure is a `MissingMethodException` when an application starts.

## Conventions

- `.editorconfig` asks for CRLF, but most of the C# files are LF. Keep the line endings (and BOM) a file already has; do not convert a file you are only editing.
  `WebView.Avalonia.cs` is CRLF with a BOM.
- Comments state the behaviour or the rule. Do not describe the CefGlue control that was removed.
- Version: `Version` in `Directory.Build.props`. Bug fix: patch. New feature: minor. Breaking change: major (see the README).
- Diagnostics: `WEBVIEW_NATIVE_TRACE=1` writes the native trace to stderr and enables the page diagnostics in `NativeBridge.js`; nothing is registered without it.
