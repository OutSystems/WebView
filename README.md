# WebView
[![WebViewControl-Avalonia](https://img.shields.io/nuget/v/WebViewControl-Avalonia.svg?style=flat&label=WebView-Avalonia)](https://www.nuget.org/packages/WebViewControl-Avalonia/)
[![WebViewControl-WPF](https://img.shields.io/nuget/v/WebViewControl-WPF.svg?style=flat&label=WebView-WPF)](https://www.nuget.org/packages/WebViewControl-WPF/)

Avalonia and WPF controls that render with the native web view of the operating system.

![Screenshot](./SampleWebView.Avalonia/screenshot.png)

WebView lets you embed web content in .NET apps without bundling a browser: it uses the web view the OS already ships.

| OS      | Web view    | x64 | ARM64 | Avalonia | WPF |
|---------|-------------|-----|-------|----------|-----|
| Windows | WebView2    | ✔️   | ✔️     | ✔️        | 🔘  |
| macOS   | WKWebView   | ✔️   | ✔️     | ✔️        | ❌  |
| Linux   | -           | ❌  | ❌    | ❌       | ❌  |

Linux was supported by the CEF based controls and is not anymore (the operating system has no web view that the control can use there): this is a breaking change.

Other breaking changes (the namespace and type names are kept): the CEF typed protected overrides and
the WPF `OnPreviewKeyDown` / Avalonia `OnKeyDown` are removed, the `GlobalSettings` `OsrEnabled`, `LogFile` and `EnableErrorLogOnly` (which had no effect) are removed, so code that sets them has to drop those lines, the constructor of `ResourceHandler` is internal, the `Download*` events are never raised, `BeforeResourceLoad` is not raised for `http(s)` requests on macOS, where WKWebView cannot intercept them, so what an application serves for them (for example ReactView's `ExternalResourceRequested`, which the UI Editor of ODC Studio uses for the images of the open module) goes to the network there and has to use a custom scheme instead,
and `WebView` derives from `BaseControl` and implements the internal `INativeBrowserOwner`. The other differences are listed in
[WebViewControl.Avalonia/README.md](WebViewControl.Avalonia/README.md#differences-to-the-cefglue-based-control).

✔️ Supported and verified | 🔘 Implemented, not yet verified at runtime (WPF was compiled but never run) | ❌ Not supported

Windows requires the Evergreen [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2) (preinstalled on Windows 11).
See [WebViewControl.Avalonia/README.md](WebViewControl.Avalonia/README.md) and [docs/NativeWebView.md](docs/NativeWebView.md) for the design and the differences between the web views.

It provides the following features:
- Strongly-typed javascript evaluation: results of javascript evaluation returns the appropriate type
- Scripts are aggregated and executed in bulk for improved performance
- Ability to evaluate javascript synchronously (from the UI thread through a nested event loop, see `WebViewControl.Avalonia/README.md`)
- Javascript error handling with call stack information
- Events to intercept and respond to resources loading
- Ability to load embedded resources using custom protocols
- Ability to disable history navigation
- Error handling
- Proxy authentication support

## Projects
- `WebViewControl.Avalonia`: the Avalonia control, and all the code shared with WPF (bridge, scripts, resources, `INativeBrowser`, macOS and Windows backends).
- `WebViewControl.Wpf`: the WPF control. It compiles the shared sources of the Avalonia project (links) and hosts the same WebView2 backend in an `HwndHost`; only the UI framework glue (`WebView.Wpf.cs`, `NativeBrowserHost.cs`, `BaseControl.cs`) is its own. `Native/UIThread.cs` abstracts the UI thread.

## Building
The WebView2 backend (Windows) is always compiled, whatever the OS of the build, so one package serves macOS and Windows (`-p:EnableWebView2=false` builds without it). The package depends on `Microsoft.Web.WebView2`, which macOS does not use.

## Releases
Binaries are released on NuGet.

## Documentation
See the [Sample](SampleWebView.Avalonia) project for an example web browser built with WebView. It demos some of the available features.

## Other
- [Avalonia FuncUI Support](https://github.com/WhiteBlackGoose/MoreFuncUI#morefuncuiwebview).

## Versioning
The version is `<major>.<minor>.<patch>`. Before the web views of the operating system replaced CEF, the minor version was the version of CEF (and a new feature
increased the major one): there is no CEF version anymore, so the rules are now the usual ones. \
Whenever you fix a bug, please increase the patch version. \
Whenever you bring a new feature, please increase the minor version. \
The major version only changes with breaking changes.
