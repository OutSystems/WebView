using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static WebViewControl.Native.Mac.Objc;

namespace WebViewControl.Native.Mac {

    /// <summary>
    /// The objective-c class (registered at runtime) that WebKit talks to. One instance is created per web view and is simultaneously:
    ///  - the WKURLSchemeHandler that serves the embedded/custom resources
    ///  - the WKScriptMessageHandler that receives the messages posted by the page (see NativeBridge.js)
    ///  - the WKNavigationDelegate and the WKUIDelegate
    /// Every callback is forwarded to the <see cref="MacBrowser"/> the instance was created for.
    /// </summary>
    internal static unsafe class MacBridgeClass {

        private const string ClassName = "RVNativeWebViewBridge";

        private const int OpenPanelDelayInMilliseconds = 50;

        private static readonly object InitializationLock = new object();
        private static readonly ConcurrentDictionary<IntPtr, MacBrowser> Instances = new ConcurrentDictionary<IntPtr, MacBrowser>();

        private static IntPtr bridgeClass;

        public static IntPtr CreateInstance(MacBrowser owner) {
            EnsureClassRegistered();
            var instance = Send(Send(bridgeClass, Sel("alloc")), Sel("init"));
            Instances[instance] = owner;
            return instance;
        }

        public static void DestroyInstance(IntPtr instance) {
            if (Instances.TryRemove(instance, out _)) {
                Release(instance);
            }
        }

        private static void EnsureClassRegistered() {
            lock (InitializationLock) {
                if (bridgeClass != IntPtr.Zero) {
                    return;
                }

                // WebKit is not loaded in the process unless we load it
                dlopen("/System/Library/Frameworks/WebKit.framework/WebKit", 2 /* RTLD_NOW */);

                var existing = Cls(ClassName);
                if (existing != IntPtr.Zero) {
                    bridgeClass = existing;
                    return;
                }

                bridgeClass = new ObjcClassBuilder(ClassName)
                    .AddProtocol("WKURLSchemeHandler")
                    .AddProtocol("WKScriptMessageHandler")
                    .AddProtocol("WKNavigationDelegate")
                    .AddProtocol("WKUIDelegate")
                    .AddMethod("webView:startURLSchemeTask:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&StartUrlSchemeTask, "v@:@@")
                    .AddMethod("webView:stopURLSchemeTask:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&StopUrlSchemeTask, "v@:@@")
                    .AddMethod("userContentController:didReceiveScriptMessage:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidReceiveScriptMessage, "v@:@@")
                    .AddMethod("webView:decidePolicyForNavigationAction:decisionHandler:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&DecidePolicyForNavigationAction, "v@:@@@?")
                    .AddMethod("webView:didCommitNavigation:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidCommitNavigation, "v@:@@")
                    .AddMethod("webView:didFinishNavigation:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidFinishNavigation, "v@:@@")
                    .AddMethod("webView:didFailNavigation:withError:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidFailNavigation, "v@:@@@")
                    .AddMethod("webView:didFailProvisionalNavigation:withError:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidFailNavigation, "v@:@@@")
                    .AddMethod("webView:didReceiveAuthenticationChallenge:completionHandler:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidReceiveAuthenticationChallenge, "v@:@@@?")
                    .AddMethod("webViewWebContentProcessDidTerminate:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&ContentProcessDidTerminate, "v@:@")
                    .AddMethod("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&CreateWebView, "@@:@@@@")
                    .AddMethod("webView:runJavaScriptAlertPanelWithMessage:initiatedByFrame:completionHandler:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&RunAlertPanel, "v@:@@@@?")
                    .AddMethod("webView:runJavaScriptConfirmPanelWithMessage:initiatedByFrame:completionHandler:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&RunConfirmPanel, "v@:@@@@?")
                    .AddMethod("webView:runJavaScriptTextInputPanelWithPrompt:defaultText:initiatedByFrame:completionHandler:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&RunTextInputPanel, "v@:@@@@@?")
                    .AddMethod("webView:runOpenPanelWithParameters:initiatedByFrame:completionHandler:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&RunOpenPanel, "v@:@@@@?")
                    .AddMethod("observeValueForKeyPath:ofObject:change:context:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&ObserveValue, "v@:@@@^v")
                    .Register();
            }
        }

        private static MacBrowser Owner(IntPtr self) => Instances.TryGetValue(self, out var browser) ? browser : null;

        // ---- WKURLSchemeHandler ---------------------------------------------------------------------------------------

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void StartUrlSchemeTask(IntPtr self, IntPtr selector, IntPtr webView, IntPtr task) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnSchemeTaskStarted(task));
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void StopUrlSchemeTask(IntPtr self, IntPtr selector, IntPtr webView, IntPtr task) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnSchemeTaskStopped(task));
        }

        // ---- WKScriptMessageHandler -----------------------------------------------------------------------------------

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void DidReceiveScriptMessage(IntPtr self, IntPtr selector, IntPtr userContentController, IntPtr message) {
            var browser = Owner(self);
            if (browser == null) {
                return;
            }

            // the page decides what the body is (a number, an array, null...): only a string can be read as one, and sending
            // UTF8String to anything else raises an Objective-C exception that Guard cannot catch and that ends the process
            var body = Send(message, Sel("body"));
            if (!IsKindOf(body, "NSString")) {
                return;
            }

            // the frame that posted the message (WebKit delivers the messages of every frame to this handler)
            var frameInfo = Send(message, Sel("frameInfo"));
            var isMainFrame = frameInfo == IntPtr.Zero || SendBool(frameInfo, Sel("isMainFrame")) != 0;
            browser.Guard(() => browser.OnScriptMessage(FromNSString(body), isMainFrame));
        }

        // ---- WKNavigationDelegate -------------------------------------------------------------------------------------

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void DecidePolicyForNavigationAction(IntPtr self, IntPtr selector, IntPtr webView, IntPtr navigationAction, IntPtr decisionHandler) {
            const long Cancel = 0;
            const long Allow = 1;

            var cancel = false;
            var browser = Owner(self);
            browser?.Guard(() => {
                var request = Send(navigationAction, Sel("request"));
                var url = FromNSUrl(Send(request, Sel("URL")));
                var method = FromNSString(Send(request, Sel("HTTPMethod")));
                var targetFrame = Send(navigationAction, Sel("targetFrame"));
                if (targetFrame == IntPtr.Zero) {
                    // A new window (target=_blank, window.open): allowed, so that WebKit asks the UI delegate for it (CreateWebView), which reports
                    // it as a popup and never creates it. It is not a navigation of the view, BeforeNavigate is not raised for it.
                    return;
                }
                var isMainFrame = SendBool(targetFrame, Sel("isMainFrame")) != 0;
                const long WKNavigationTypeBackForward = 2;
                var isBackForward = SendLong(navigationAction, Sel("navigationType")) == WKNavigationTypeBackForward;
                cancel = browser.OnNavigationRequested(url, method, isMainFrame, isBackForward);
            });

            // the decision handler must always be called, exactly once
            Block.Call(decisionHandler, cancel ? Cancel : Allow);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void DidCommitNavigation(IntPtr self, IntPtr selector, IntPtr webView, IntPtr navigation) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnNavigationCommitted());
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void DidFinishNavigation(IntPtr self, IntPtr selector, IntPtr webView, IntPtr navigation) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnNavigationFinished());
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void DidFailNavigation(IntPtr self, IntPtr selector, IntPtr webView, IntPtr navigation, IntPtr error) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnNavigationFailed(
                (int)SendLong(error, Sel("code")),
                FromNSString(Send(error, Sel("localizedDescription"))),
                FromNSUrl(Send(Send(error, Sel("userInfo")), Sel("objectForKey:"), NSString("NSErrorFailingURLKey")))));
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void DidReceiveAuthenticationChallenge(IntPtr self, IntPtr selector, IntPtr webView, IntPtr challenge, IntPtr completionHandler) {
            const long PerformDefaultHandling = 1; // NSURLSessionAuthChallengePerformDefaultHandling

            var disposition = PerformDefaultHandling;
            var credential = IntPtr.Zero;
            var browser = Owner(self);
            browser?.Guard(() => (disposition, credential) = browser.OnAuthenticationChallenge(challenge));

            // the completion handler must always be called, exactly once
            Block.Call(completionHandler, disposition, credential);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void ContentProcessDidTerminate(IntPtr self, IntPtr selector, IntPtr webView) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnContentProcessTerminated());
        }

        // ---- key value observing (the title and the url of the web view) ----------------------------------------------

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void ObserveValue(IntPtr self, IntPtr selector, IntPtr keyPath, IntPtr obj, IntPtr change, IntPtr context) {
            var browser = Owner(self);
            browser?.Guard(() => browser.OnObservedValueChanged(FromNSString(keyPath)));
        }

        // ---- WKUIDelegate ---------------------------------------------------------------------------------------------

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static IntPtr CreateWebView(IntPtr self, IntPtr selector, IntPtr webView, IntPtr configuration, IntPtr navigationAction, IntPtr windowFeatures) {
            var browser = Owner(self);
            browser?.Guard(() => {
                var url = FromNSUrl(Send(Send(navigationAction, Sel("request")), Sel("URL")));
                browser.OnPopupRequested(url);
            });
            // never create the popup, the owner decides what to do with the url
            return IntPtr.Zero;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void RunAlertPanel(IntPtr self, IntPtr selector, IntPtr webView, IntPtr message, IntPtr frame, IntPtr completionHandler) {
            RunPanel(self, JavascriptDialogKind.Alert, message, IntPtr.Zero, completionHandler);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void RunConfirmPanel(IntPtr self, IntPtr selector, IntPtr webView, IntPtr message, IntPtr frame, IntPtr completionHandler) {
            RunPanel(self, JavascriptDialogKind.Confirm, message, IntPtr.Zero, completionHandler);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void RunTextInputPanel(IntPtr self, IntPtr selector, IntPtr webView, IntPtr prompt, IntPtr defaultText, IntPtr frame, IntPtr completionHandler) {
            RunPanel(self, JavascriptDialogKind.Prompt, prompt, defaultText, completionHandler);
        }

        // Without this method WebKit silently ignores clicks on <input type="file">, so the file dialog never opens.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void RunOpenPanel(IntPtr self, IntPtr selector, IntPtr webView, IntPtr parameters, IntPtr frame, IntPtr completionHandler) {
            var browser = Owner(self);
            if (browser == null || browser.FileDialogsDisabled) {
                // nil: nothing was chosen
                Block.Call(completionHandler, IntPtr.Zero);
                return;
            }

            var allowsDirectories = SendBool(parameters, Sel("allowsDirectories"));
            var allowsMultipleSelection = SendBool(parameters, Sel("allowsMultipleSelection"));

            // WebKit asks for the panel before it delivers the message with the "accept" of the input that was clicked, which the page
            // posted first. The panel is shown a moment later so that the message is handled by then. The handler outlives this callback.
            var handler = Block_copy(completionHandler);
            Avalonia.Threading.DispatcherTimer.RunOnce(() => browser.Guard(() => {
                try {
                    if (browser.IsDisposed) {
                        // the view was closed in the meantime: nothing was chosen, and no panel for a view that is gone
                        Block.Call(handler, IntPtr.Zero);
                        return;
                    }
                    ShowOpenPanel(browser.TakeLastFileAcceptFilter(), allowsDirectories, allowsMultipleSelection, handler);
                } catch {
                    // the page is waiting for the answer: nothing was chosen
                    try {
                        Block.Call(handler, IntPtr.Zero);
                    } catch {
                        // nothing else to do
                    }
                    throw;
                } finally {
                    Block_release(handler);
                }
            }), TimeSpan.FromMilliseconds(OpenPanelDelayInMilliseconds));
        }

        private static void ShowOpenPanel(FileAcceptFilter filter, byte allowsDirectories, byte allowsMultipleSelection, IntPtr completionHandler) {
            var panel = Send(Cls("NSOpenPanel"), Sel("openPanel"));
            Send(panel, Sel("setCanChooseFiles:"), (byte)1);
            Send(panel, Sel("setCanChooseDirectories:"), allowsDirectories);
            Send(panel, Sel("setAllowsMultipleSelection:"), allowsMultipleSelection);

            ApplyAcceptFilter(panel, filter);

            // runModal blocks until the user answers
            const long NSModalResponseOK = 1;
            var urls = SendLong(panel, Sel("runModal")) == NSModalResponseOK ? Send(panel, Sel("URLs")) : IntPtr.Zero;
            Block.Call(completionHandler, urls);
        }

        // Restricts the panel to the types of the "accept" attribute. Needs UTType (macOS 11), without it every file can be chosen.
        private static void ApplyAcceptFilter(IntPtr panel, FileAcceptFilter filter) {
            if (filter.IsEmpty) {
                return;
            }
            dlopen("/System/Library/Frameworks/UniformTypeIdentifiers.framework/UniformTypeIdentifiers", 2 /* RTLD_NOW */);
            var utType = Cls("UTType");
            if (utType == IntPtr.Zero) {
                return;
            }

            var types = Send(Cls("NSMutableArray"), Sel("array"));
            void Add(IntPtr type) {
                if (type != IntPtr.Zero) {
                    Send(types, Sel("addObject:"), type);
                }
            }

            foreach (var extension in filter.Extensions) {
                Add(Send(utType, Sel("typeWithFilenameExtension:"), NSString(extension)));
            }
            foreach (var mimeType in filter.MimeTypes) {
                switch (mimeType) {
                    case "image/*":
                        Add(Send(utType, Sel("typeWithIdentifier:"), NSString("public.image")));
                        break;
                    case "audio/*":
                        Add(Send(utType, Sel("typeWithIdentifier:"), NSString("public.audio")));
                        break;
                    case "video/*":
                        Add(Send(utType, Sel("typeWithIdentifier:"), NSString("public.movie")));
                        break;
                    default:
                        Add(Send(utType, Sel("typeWithMIMEType:"), NSString(mimeType)));
                        break;
                }
            }

            // when none of the entries is a known type, keep the panel unrestricted instead of one that cannot select anything
            if (SendLong(types, Sel("count")) > 0) {
                Send(panel, Sel("setAllowedContentTypes:"), types);
            }
        }

        private static void RunPanel(IntPtr self, JavascriptDialogKind kind, IntPtr message, IntPtr defaultValue, IntPtr completionHandler) {
            var browser = Owner(self);
            if (browser == null) {
                CompleteDialog(kind, completionHandler, false, null);
                return;
            }

            var text = FromNSString(message);
            var defaultText = FromNSString(defaultValue);

            // the handler may be completed after this callback returns, so it has to be retained
            var handler = Block_copy(completionHandler);

            // The block must be called, and released, exactly once: the owner can answer twice, or answer and then fail (which leaves
            // the dialog as "not handled" below). The answer is decided here, before it is dispatched to the UI thread.
            var answered = new OnceOnly();
            // an owner that never answers must not leave the block uncalled when the view is disposed (tracked before the owner is asked:
            // it can answer before it returns)
            Action dismiss = () => {
                if (answered.TryEnter()) {
                    CompleteDialog(kind, handler, false, null);
                    Block_release(handler);
                }
            };
            browser.TrackDialog(dismiss);
            var handled = false;
            browser.Guard(() => {
                handled = browser.OnJavascriptDialog(kind, text, defaultText, (accepted, value) => {
                    if (!answered.TryEnter()) {
                        return;
                    }
                    browser.UntrackDialog(dismiss);
                    // WebKit expects its completion handler to be called, also when the web view is gone: the dialog is dismissed then
                    browser.RunOnUIThread(() => {
                        CompleteDialog(kind, handler, accepted, value);
                        Block_release(handler);
                    }, onSkipped: () => {
                        CompleteDialog(kind, handler, false, null);
                        Block_release(handler);
                    });
                });
            });

            if (!handled) {
                // no one is interested in the dialog, dismiss it
                browser.UntrackDialog(dismiss);
                dismiss();
            }
        }

        private static void CompleteDialog(JavascriptDialogKind kind, IntPtr handler, bool accepted, string value) {
            switch (kind) {
                case JavascriptDialogKind.Alert:
                    Block.Call(handler);
                    break;
                case JavascriptDialogKind.Confirm:
                    Block.Call(handler, (byte)(accepted ? 1 : 0));
                    break;
                default:
                    Block.Call(handler, accepted ? NSString(value ?? string.Empty) : IntPtr.Zero);
                    break;
            }
        }
    }
}
