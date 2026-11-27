using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using WebViewControl.Native;

namespace WebViewControl {

    partial class WebView {

        public static readonly DependencyProperty AddressProperty = DependencyProperty.Register(nameof(Address), typeof(string), typeof(WebView));

        public string Address {
            get => (string) GetValue(AddressProperty);
            set => SetValue(AddressProperty, value);
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e) {
            base.OnPropertyChanged(e);

            if (e.Property == AddressProperty) {
                InternalAddress = (string) e.NewValue;
            }
        }

        partial void ExtraInitialize() {
            Content = host;
            Focusable = true;

            // the web view is released when the window that hosts it is closed
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) {
            var window = Window.GetWindow(this);
            if (window != null) {
                window.Closed -= OnHostWindowClosed;
                window.Closed += OnHostWindowClosed;
            }
        }

        private void OnHostWindowClosed(object sender, EventArgs e) {
            ((Window) sender).Closed -= OnHostWindowClosed;
            Dispose();
        }

        protected override void OnGotFocus(RoutedEventArgs e) {
            base.OnGotFocus(e);

            // use async call to avoid reentrancy, otherwise the webview will fight to get the focus
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action) (() => {
                if (!isDisposing && browser.IsCreated && !OnSetFocus(isSystemEvent: true)) {
                    browser.Focus();
                    OnGotFocus();
                }
            }));
        }

        protected override void InternalDispose() => Dispose();

        /// <summary>
        /// Runs the action in the UI thread: immediately when already in it, or asynchronously otherwise.
        /// </summary>
        private static void RunInUI(Action action) {
            if (UIThread.CheckAccess()) {
                action();
            } else {
                UIThread.Post(action);
            }
        }

        private void AsyncExecuteInUI(Action action) {
            if (isDisposing) {
                return;
            }
            // use async call to avoid dead-locks, otherwise if the source action tries to to evaluate js it would block
            UIThread.Post(() => {
                if (!isDisposing) {
                    ExecuteWithAsyncErrorHandling(action);
                }
            });
        }

        internal void InitializeBrowser(int initialWidth, int initialHeight) {
            EnsureBrowserCreated(initialWidth, initialHeight);
        }

        /// <summary>
        /// Called when the webview is requesting focus. Return false to allow the
        /// focus to be set or true to cancel setting the focus.
        /// <paramref name="isSystemEvent">True if is a system focus event, or false if is a navigation</paramref>
        /// </summary>
        protected virtual bool OnSetFocus(bool isSystemEvent) => false;
    }
}
