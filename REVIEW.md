# REVIEW.md

Review rules for this repository, for human reviewers and review agents. A review agent reads this file as authoritative, at the base branch of the
change under review, and applies the severity each rule states. `CLAUDE.md` says how to make a change (layout, build and test commands, the rules
that are easy to break) and `docs/NativeWebView.md` holds the design; this file adds what a reviewer checks on a pull request and how hard to push.

Severities (a rule's own heading severity wins over these definitions): **MUST** names an application, a page or a user that gets a wrong result, a
crash or a hang; **SHOULD** is right today and wrong after a plausible change (another page, another OS, the other UI framework); **COULD** changes
nothing an application or a page can observe.

## What this repository is, for a reviewer

- **One control, two engines.** WKWebView on macOS (`Mac/`, Objective-C through P/Invoke) and WebView2 on Windows (`Windows/`). Applications
  expect the same behaviour from both; where WebKit and Chromium differ, the control either hides the difference or documents it.
- **Two UI frameworks, one source tree.** `WebViewControl.Wpf` compiles `WebViewControl.Avalonia/**/*.cs` by glob, minus a hand-kept exclusion list.
- **`NativeBridge.js` runs inside every page**, in every frame of every document, before the page's own scripts. Whatever it does, the page can
  see.
- **No CI runs here** (`CLAUDE.md`, Build and test). Every test result in a review comes from a local run.

## Rules

### 1. The live-browser suites ran, on each OS the change touches (MUST when one fails)

On macOS `dotnet test` skips the live-browser suites (Avalonia needs the main thread), so a green `dotnet test` there proves nothing about the
browser. They run with `dotnet run --project tests/Tests.WebView` (NUnitLite arguments after `--`). On Windows they run with `dotnet test`.

- Run the whole suite at the PR head on the OS you have, and the suites of what the change touches.
- Say in the review which suites ran, on which OS, and what could not run. A change to shared code (`Native/`, `NativeBridge.js`, the shared
  partials) that ran on one OS only is reported as not verified on the other, never as passing.
- A run writes `TestResult.xml`, which is ignored: it holds the user and machine names of whoever ran it, so a PR that adds it is a **MUST**.

### 2. Both engines behave the same, or the difference is documented (MUST when an application gets a different result)

Walk each change through both backends. Where the engines differ (how WebKit applies a stylesheet whose `@import`s are still loading, when it fires
`load`, which schemes it lets the host intercept, what it does with a moved element), the change says which engine does what, and its tests:

- assert the result both engines must give on both, and
- gate what only one engine does to that OS (`OperatingSystem.IsMacOS()`, `IgnoreUnlessWebView2()`), so the suite does not fail on the other.

A test that asserts WebKit-only behaviour without a gate fails on Windows: **MUST**.

### 3. What `NativeBridge.js` does, the page can observe (MUST when it changes what a page computes; SHOULD otherwise)

The bridge shares the page's DOM, CSSOM and globals. For each change to it, list what a page could see:

- nodes it adds, moves or removes (a moved `<style>` is parsed again by WebKit, and its imports fetched again);
- entries in `document.styleSheets`, rule indexes, `cssRules`, computed styles and the cascade order;
- browser methods or setters it wraps (`disabled`, `insertRule`...), listeners it adds, globals it defines;
- mutation records it causes, which the page's own `MutationObserver` receives;
- Content-Security-Policy: an element the bridge creates must be allowed by the page's policy (nonce), or the bridge must undo its change.

A side effect that changes what a page computes, with no comment in the code that states it as an accepted trade-off, is a **MUST**. A
documented one is not a finding unless a consumer (rule 7) depends on it.

### 4. A test can fail (MUST for a bug fix whose test passes without it)

- A bug fix comes with a test that fails with the fix removed. Ask the PR how this was shown, or show it: remove the fix, run the test, put the fix
  back.
- A test about something that is still loading uses a server that answers late (`StylesheetImportTests.SlowServer`), never a `data:` URL or a
  local resource that loads at once: those hide every timing bug. A resource fetched again must not be served from the cache (`no-store`), or a
  second fetch is invisible.
- A test that checks a pixel, a colour or a size reads it from the page (`getComputedStyle`), right after the step under test, before anything
  could have repaired it.
- Waits are bounded and say what they wait for; a test that can only pass after a sleep longer than the delay it measures proves nothing.

### 5. The page is not trusted (MUST)

`CLAUDE.md` ("The page is not trusted") is the rule. A finding is any change that:

- relies on the top-frame check in `NativeBridge.js` for security (a frame can skip it; the native side decides);
- sends an Objective-C selector to an object that came from the page without checking its class first (an unrecognized selector ends the
  process);
- widens what `Native/BridgeMessageFilter.cs`, `Mac/MacBridgeClass.cs` or the origin check in `Windows/WinBrowser.cs` accept, without a unit test
  of the new decision;
- turns off web security: `--disable-web-security` is never passed (CORS goes through `Native/CorsResourceFetcher.cs`).

### 6. Completions, threads and disposal (MUST)

- A deferral, an Objective-C completion block or a resource request is completed exactly once, whatever the application's handler does or throws
  (`Native/OnceOnly.cs`). After disposal, a WebView2 deferral or resource request is not touched any more, and a WebKit completion block
  (navigation and UI delegates, dialogs) is still called once: removing such a call leaves the page blocked.
- Disposal aborts the pending scripts as soon as it starts (`InnerDispose`); a call that awaits a script must end.
- UI objects are touched on the UI thread (`Native/UIThread.cs`); WPF supports one UI thread at a time (`UIThread.Capture`).
- A failed WebView2 environment is not cached; one environment exists per value of "ignore certificate errors".

Walk the failure path too: the handler throws, the view is disposed while the call is pending, the browser process is gone.

### 7. Callers in other repositories (MUST when one breaks)

- Removing or renaming an `internal` or `public` member: search the `InternalsVisibleTo` assemblies (`Properties/AssemblyInfo.cs`) and their
  repositories first. "No caller here" is not "unused"; the failure is a `MissingMethodException` when an application starts.
- A change to what the page can observe (rule 3) or to request interception: check how ReactView and the UI editor use it (for example code
  that walks `document.styleSheets` or addresses rules by index), and say which consumers were checked.
- A change of behaviour visible to applications bumps `Version` in `Directory.Build.props` as the README says (patch, minor, major).

### 8. Both UI frameworks build (SHOULD; MUST when one fails to build)

- A file compiled by both projects uses no Avalonia or WPF type. A new framework-specific file is added to the WPF project's exclusion list.
- Framework differences go in the `WebView.Avalonia.cs` / `WebView.Wpf.cs` partials, not in `#if WPF` in shared files (`Native/UIThread.cs`
  is the one exception).
- A shared change builds both projects (the WPF one with `-p:EnableWindowsTargeting=true` on macOS). Say if it was not built.

### 9. Scripts and frames (SHOULD)

- `EvaluateScript*`, `ExecuteScript*` and `...InFrame` run in the main frame only and throw `NotSupportedException` for a named frame.
- Frame settings (keyboard, context menu, file dialogs) are applied in every frame by the first block of `NativeBridge.js`; the bridge itself only
  in the top frame. A change to one keeps the other as it is.

## Not findings here

- A file's line endings or BOM, as long as the change keeps what the file already had (`CLAUDE.md`, Conventions). Converting a file the change
  only edits is a **COULD**.
- Comments that do not mention the CefGlue control that was removed: they are not supposed to.
- Linux: it is out of scope.
- Windows-only or WPF checks that could not run on the reviewer's machine: they are reported as not run (rule 1), not as findings.
- A side effect of `NativeBridge.js` that the code documents as an accepted trade-off, unless a consumer depends on it (rule 3).
