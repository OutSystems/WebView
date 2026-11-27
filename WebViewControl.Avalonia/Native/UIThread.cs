using System;
#if WPF
using System.Windows.Threading;
#else
using Avalonia.Threading;
#endif

namespace WebViewControl.Native {

    /// <summary>
    /// The UI thread of the application, independent of the UI framework (Avalonia or WPF).
    /// </summary>
    internal static class UIThread {

#if WPF
        private static Dispatcher dispatcher;

        /// <summary>
        /// Must be called from the UI thread before the dispatcher is used (WPF has no global UI thread dispatcher).
        /// </summary>
        public static void Capture() => dispatcher ??= Dispatcher.CurrentDispatcher;

        public static bool CheckAccess() => dispatcher == null || dispatcher.CheckAccess();

        public static void Post(Action action, bool highPriority = false) {
            var target = dispatcher ?? throw new InvalidOperationException("The UI thread was not captured yet");
            target.BeginInvoke(highPriority ? DispatcherPriority.Send : DispatcherPriority.Normal, action);
        }
#else
        public static void Capture() { }

        public static bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

        public static void Post(Action action, bool highPriority = false) =>
            Dispatcher.UIThread.Post(action, highPriority ? DispatcherPriority.Send : DispatcherPriority.Normal);
#endif
    }
}
