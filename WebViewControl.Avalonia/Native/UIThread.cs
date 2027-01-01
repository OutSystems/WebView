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

        private static readonly object captureLock = new object();

        /// <summary>
        /// Must be called from the UI thread before the dispatcher is used (WPF has no global UI thread dispatcher). The web views
        /// of an application share one UI thread: the native objects can only be used in the thread that created them, and everything
        /// that is posted goes to the dispatcher that was captured first. A view created in another UI thread is refused, instead of
        /// having its calls run in the wrong thread. When the first dispatcher is gone, the next view captures its own.
        /// </summary>
        public static void Capture() {
            var current = Dispatcher.CurrentDispatcher;
            lock (captureLock) {
                var captured = dispatcher;
                if (captured == null || captured.HasShutdownStarted || captured.HasShutdownFinished) {
                    dispatcher = current;
                } else if (captured != current) {
                    throw new InvalidOperationException("The web views have to be created in the same UI thread (a single WPF UI thread is supported)");
                }
            }
        }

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
