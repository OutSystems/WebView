using System;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using WebViewControl.Native;

namespace WebViewControl {

    partial class WebView {

        /// <summary>
        /// The element that has the keyboard focus when the view is focused (used through InternalsVisibleTo by libraries built on this control).
        /// </summary>
        internal IInputElement FocusableElement => host;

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

        partial void DetectDesignMode(ref bool isDesignMode) {
            isDesignMode = System.ComponentModel.DesignerProperties.GetIsInDesignMode(this);
        }

        partial void ExtraInitialize() {
            // (not hosted in a designer: the host is what creates the native web view)
            Content = isInDesignMode ? null : host;
            Focusable = true;

            // the web view is released when the window that hosts it is closed
            Loaded += OnLoaded;
        }

        // the window that hosts the view now (a view can be moved to another window)
        private Window hostWindow;

        private void OnLoaded(object sender, RoutedEventArgs e) {
            var window = Window.GetWindow(this);
            if (window == hostWindow) {
                return;
            }

            // the window that was left must not dispose a view that is shown somewhere else
            if (hostWindow != null) {
                hostWindow.Closed -= OnHostWindowClosed;
            }
            hostWindow = window;
            if (window != null) {
                window.Closed += OnHostWindowClosed;
            }
        }

        private void OnHostWindowClosed(object sender, EventArgs e) {
            var window = (Window) sender;
            window.Closed -= OnHostWindowClosed;
            if (window != hostWindow) {
                return; // not the window of the view anymore
            }
            hostWindow = null;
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

        // the exceptions that no one handled are thrown in the dispatcher, so that they reach the
        // unhandled exception handling of the application (it must not be an invoke, which would not forward the exception to it)
        partial void ForwardExceptionExtra(ExceptionDispatchInfo exceptionInfo) {
            UIThread.Post(() => {
                if (!isDisposing) {
                    exceptionInfo.Throw();
                }
            });
        }

        /// <summary>
        /// Called when the webview is requesting focus. Return false to allow the
        /// focus to be set or true to cancel setting the focus.
        /// <paramref name="isSystemEvent">True if is a system focus event, or false if is a navigation</paramref>
        /// </summary>
        protected virtual bool OnSetFocus(bool isSystemEvent) => false;
    }
}
