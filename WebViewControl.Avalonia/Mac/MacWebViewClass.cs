using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static WebViewControl.Native.Mac.Objc;

namespace WebViewControl.Native.Mac {

    /// <summary>
    /// A WKWebView subclass (registered at runtime) that tells the <see cref="MacBrowser"/> when something coming from outside of the web view
    /// (files of the finder, text of another application) is dragged over it, which WebKit does not expose. Everything else is left to WKWebView.
    /// </summary>
    internal static unsafe class MacWebViewClass {

        private const string ClassName = "RVNativeWKWebView";
        private const string FilenamesPasteboardType = "NSFilenamesPboardType";
        private const string TextPasteboardType = "public.utf8-plain-text";

        private static readonly object InitializationLock = new object();
        private static readonly ConcurrentDictionary<IntPtr, MacBrowser> Instances = new ConcurrentDictionary<IntPtr, MacBrowser>();

        private static IntPtr webViewClass;

        /// <summary>
        /// Creates the web view (initWithFrame:configuration:), the <paramref name="owner"/> is told about the external drags over it.
        /// </summary>
        public static IntPtr CreateInstance(MacBrowser owner, CGRect frame, IntPtr configuration) {
            EnsureClassRegistered();
            var instance = Send(Send(webViewClass, Sel("alloc")), Sel("initWithFrame:configuration:"), frame, configuration);
            Instances[instance] = owner;
            return instance;
        }

        public static void Forget(IntPtr instance) {
            Instances.TryRemove(instance, out _);
        }

        private static void EnsureClassRegistered() {
            lock (InitializationLock) {
                if (webViewClass != IntPtr.Zero) {
                    return;
                }

                var existing = Cls(ClassName);
                if (existing != IntPtr.Zero) {
                    webViewClass = existing;
                    return;
                }

                webViewClass = new ObjcClassBuilder(ClassName, "WKWebView")
                    .AddMethod("draggingEntered:", (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, long>)&DraggingEntered, "Q@:@")
                    .Register();
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static long DraggingEntered(IntPtr self, IntPtr selector, IntPtr draggingInfo) {
            if (Instances.TryGetValue(self, out var browser)) {
                browser.Guard(() => browser.OnExternalDragEntered(ReadFilePaths(draggingInfo), ReadText(draggingInfo)));
            }

            // WebKit decides what to do with the drag
            var super = new ObjcSuper { Receiver = self, SuperClass = class_getSuperclass(webViewClass) };
            return SendSuper(ref super, selector, draggingInfo);
        }

        private static string[] ReadFilePaths(IntPtr draggingInfo) {
            var pasteboard = Send(draggingInfo, Sel("draggingPasteboard"));
            var paths = Send(pasteboard, Sel("propertyListForType:"), NSString(FilenamesPasteboardType));
            if (paths == IntPtr.Zero || !RespondsTo(paths, "objectAtIndex:")) {
                return null;
            }

            var result = new List<string>();
            var count = SendLong(paths, Sel("count"));
            for (long i = 0; i < count; i++) {
                // the pasteboard is filled by another application: its items are only read as strings when they are strings
                var item = Send(paths, Sel("objectAtIndex:"), (IntPtr)i);
                if (!IsKindOf(item, "NSString")) {
                    continue;
                }
                var path = FromNSString(item);
                if (!string.IsNullOrEmpty(path)) {
                    result.Add(path);
                }
            }
            return result.Count == 0 ? null : result.ToArray();
        }

        private static string ReadText(IntPtr draggingInfo) {
            var pasteboard = Send(draggingInfo, Sel("draggingPasteboard"));
            var text = Send(pasteboard, Sel("stringForType:"), NSString(TextPasteboardType));
            return text == IntPtr.Zero ? null : FromNSString(text);
        }
    }
}
