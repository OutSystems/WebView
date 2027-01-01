using System;

namespace WebViewControl.Native {

    /// <summary>
    /// What the native browsers of every OS have in common: the owner, the disposed state and the way the work is brought back to the UI thread
    /// and the errors reported. A fix of one of these is a fix of all the backends.
    /// </summary>
    internal abstract class NativeBrowserBase {

        protected readonly INativeBrowserOwner owner;

        // true once the browser is disposed: the native objects are gone then
        protected bool disposed;

        private string lastTitle;

        protected NativeBrowserBase(INativeBrowserOwner owner) {
            this.owner = owner;
        }

        public abstract string Title { get; }

        /// <summary>
        /// Runs the action in the UI thread (at once when already there), unless the browser is disposed.
        /// </summary>
        /// <param name="onSkipped">Called in the UI thread when the action will never run because the browser was disposed. Native web views expect
        /// their handlers to be called in the UI thread, so what is skipped is still done where the action would have run.</param>
        internal void RunOnUIThread(Action action, Action onSkipped = null) {
            if (disposed) {
                if (onSkipped != null) {
                    PostOrRun(() => Guard(onSkipped));
                }
                return;
            }
            PostOrRun(() => {
                if (!disposed) {
                    Guard(action);
                } else if (onSkipped != null) {
                    Guard(onSkipped);
                }
            });
        }

        /// <summary>
        /// Runs the action in the UI thread: immediately when already in it, or asynchronously otherwise.
        /// </summary>
        internal static void PostOrRun(Action action) {
            if (UIThread.CheckAccess()) {
                action();
            } else {
                UIThread.Post(action);
            }
        }

        /// <summary>
        /// The callbacks of a native web view must not throw (an exception cannot cross the native boundary): forwards the exceptions to the owner instead.
        /// </summary>
        /// <param name="onError">Called after the exception was reported, to complete what the action left open.</param>
        internal void Guard(Action action, Action onError = null) {
            try {
                action();
            } catch (Exception e) {
                ReportError(e);
                onError?.Invoke();
            }
        }

        internal void ReportError(Exception e) {
            if (e == null) {
                return;
            }
            try {
                owner.OnError(e);
            } catch {
                // nothing else to do
            }
        }

        /// <summary>
        /// Tells the owner the title, when it changed since the last time.
        /// </summary>
        protected void NotifyTitle() {
            var title = Title;
            if (title != lastTitle) {
                lastTitle = title;
                owner.OnTitleChanged(title);
            }
        }
    }
}
