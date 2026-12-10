using System;

namespace WebViewControl.Native.Win {

    internal static class WinEventLoop {

        /// <summary>
        /// Processes the pending messages of the UI thread, waiting up to the specified time for one to arrive.
        /// Used to wait synchronously for results that are delivered through the UI thread (a nested message loop).
        /// False when the application is quitting (a quit message was found, it is posted again for the outer loop): waiting on goes
        /// nowhere, because the message that was posted again makes every following wait return at once.
        /// </summary>
        public static bool ProcessEvents(int milliseconds) {
            Win32.MsgWaitForMultipleObjectsEx(0, null, (uint)milliseconds, Win32.QS_ALLINPUT, Win32.MWMO_INPUTAVAILABLE);

            while (Win32.PeekMessage(out var message, IntPtr.Zero, 0, 0, Win32.PM_REMOVE)) {
                if (message.message == Win32.WM_QUIT) {
                    // not ours to consume, let the outer loop see it
                    Win32.PostQuitMessage((int)message.wParam);
                    return false;
                }
                Win32.TranslateMessage(ref message);
                Win32.DispatchMessage(ref message);
            }
            return true;
        }
    }
}
