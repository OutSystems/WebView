using System;
using NUnit.Framework;
using WebViewControl;
using WebViewControl.Native;
using WebViewControl.Native.Mac;

namespace Tests.WebView {

    // The page is not trusted: a frame can post to the native side whatever it wants, so the native side decides which messages reach the registered objects.
    [Platform("MacOsX")]
    public class MacBrowserBridgeTests {

        private class RecordingOwner : INativeBrowserOwner {
            public int Messages;
            public string LastMessage;

            public void OnScriptMessage(string json) {
                Messages++;
                LastMessage = json;
            }

            public bool OnNavigating(string url, string method, bool isMainFrame, bool isBackForward) => false;
            public void OnNavigationCommitted(string url) { }
            public void OnNavigationFinished(string url) { }
            public void OnNavigationFailed(string url, int errorCode, string description) { }
            public void OnExternalDragEntered(string[] filePaths, string text) { }
            public void OnExternalFilesDropped(string[] filePaths) { }
            public void OnResourceRequested(ResourceRequest request) { }
            public void OnTitleChanged(string title) { }
            public void OnAddressChanged(string url) { }
            public void OnProcessTerminated(ProcessTerminationReason reason, string details) { }
            public bool OnPopupRequested(string url) => false;
            public void OnFocusLeft() { }
            public bool OnJavascriptDialog(JavascriptDialogKind kind, string message, string defaultValue, Action<bool, string> complete) => false;
            public bool FileDialogsDisabled => false;
            public void OnBrowserInitialized() { }
            public void OnBrowserCreationFailed(Exception exception) { }
            public void OnError(Exception exception) { }
            public bool OnAuthenticationRequested(bool isProxy, string host, int port, string realm, out string userName, out string password) {
                userName = null;
                password = null;
                return false;
            }
            public bool OnCertificateError(string host) => false;
            public bool IgnoreCertificateErrors => false;
        }

        private const string Call = "{\"t\":\"call\",\"id\":1}";

        [Test(Description = "A message of the main frame reaches the registered objects")]
        public void MessageOfTheMainFrameIsBridged() {
            var owner = new RecordingOwner();
            new MacBrowser(owner).OnScriptMessage(Call, isMainFrame: true);

            Assert.AreEqual(1, owner.Messages);
            Assert.AreEqual(Call, owner.LastMessage);
        }

        [Test(Description = "A message of a frame that is not the main one (it can skip the check of the page) never reaches the registered objects")]
        public void MessageOfAFrameIsNotBridged() {
            var owner = new RecordingOwner();
            new MacBrowser(owner).OnScriptMessage(Call, isMainFrame: false);

            Assert.AreEqual(0, owner.Messages);
        }
    }
}
