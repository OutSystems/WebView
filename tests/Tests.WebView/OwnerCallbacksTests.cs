using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl;
using WebViewControl.Native;

namespace Tests.WebView {

    // The answers the web view gives to what the native web views ask (certificates, credentials, dialogs, popups, process ends)
    public class OwnerCallbacksTests : WebViewTestBase {

        private INativeBrowserOwner Owner => TargetView;

        [TestCase(true)]
        [TestCase(false)]
        [Test(Description = "A certificate error is accepted only when the view was asked to ignore them")]
        public async Task CertificateErrorFollowsTheSetting(bool ignore) {
            await Run(() => {
                TargetView.IgnoreCertificateErrors = ignore;

                Assert.AreEqual(ignore, Owner.OnCertificateError("example.com"));
                return Task.CompletedTask;
            });
        }

        [Test(Description = "Without credentials set, an authentication request is not answered")]
        public async Task NoCredentialsWithoutProxyAuthentication() {
            await Run(() => {
                TargetView.ProxyAuthentication = null;

                var answered = Owner.OnAuthenticationRequested(true, "proxy", 8080, "realm", out var userName, out var password);

                Assert.IsFalse(answered);
                Assert.IsNull(userName);
                Assert.IsNull(password);
                return Task.CompletedTask;
            });
        }

        [Test(Description = "With the proxy authentication set, an authentication request gets its credentials")]
        public async Task CredentialsFromProxyAuthentication() {
            await Run(() => {
                TargetView.ProxyAuthentication = new ProxyAuthentication { UserName = "user", Password = "secret" };

                var answered = Owner.OnAuthenticationRequested(true, "proxy", 8080, "realm", out var userName, out var password);

                Assert.IsTrue(answered);
                Assert.AreEqual("user", userName);
                Assert.AreEqual("secret", password);
                return Task.CompletedTask;
            });
        }

        [Test(Description = "A dialog of the page is not taken over when nobody listens to it")]
        public async Task DialogIsNotHandledWithoutASubscriber() {
            await Run(() => {
                var handled = Owner.OnJavascriptDialog(JavascriptDialogKind.Confirm, "sure?", null, (_, __) => Assert.Fail("completed by itself"));

                Assert.IsFalse(handled);
                return Task.CompletedTask;
            });
        }

        [Test(Description = "A dialog of the page is shown to the subscriber and completed when it is closed")]
        public async Task DialogIsCompletedWhenTheSubscriberClosesIt() {
            await Run(() => {
                string shown = null;
                Action close = null;
                TargetView.JavacriptDialogShown += (text, closeDialog) => {
                    shown = text;
                    close = closeDialog;
                };
                var completed = new List<(bool, string)>();

                var handled = Owner.OnJavascriptDialog(JavascriptDialogKind.Confirm, "sure?", null, (accepted, text) => completed.Add((accepted, text)));

                Assert.IsTrue(handled);
                Assert.AreEqual("sure?", shown);
                Assert.IsEmpty(completed, "completed before the subscriber closed the dialog");
                close();
                Assert.AreEqual(1, completed.Count);
                Assert.IsTrue(completed[0].Item1, "the dialog is accepted");
                Assert.AreEqual(string.Empty, completed[0].Item2);
                return Task.CompletedTask;
            });
        }

        [TestCase(null)]
        [TestCase("relative/path")]
        [TestCase("not a url")]
        [Test(Description = "A popup without an address that can be opened is refused")]
        public async Task PopupWithoutAnAbsoluteAddressIsRefused(string url) {
            await Run(() => {
                var raised = false;
                TargetView.PopupOpening += _ => raised = true;

                Assert.IsFalse(Owner.OnPopupRequested(url));
                Assert.IsFalse(raised);
                return Task.CompletedTask;
            });
        }

        [Test(Description = "A popup is given to the subscriber, which decides what to do with it")]
        public async Task PopupIsGivenToTheSubscriber() {
            await Run(() => {
                string opened = null;
                TargetView.PopupOpening += url => opened = url;

                Assert.IsTrue(Owner.OnPopupRequested("https://example.com/page"));
                Assert.AreEqual("https://example.com/page", opened);
                return Task.CompletedTask;
            });
        }

        [Test(Description = "A subscriber that throws does not break the page: the popup is refused and the exception is reported")]
        public async Task PopupSubscriberThatThrowsIsReported() {
            var reported = new TaskCompletionSource<Exception>();
            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    TargetView.PopupOpening += _ => throw new InvalidOperationException("subscriber failed");

                    Assert.IsFalse(Owner.OnPopupRequested("https://example.com/page"));

                    var exception = await reported.Task;
                    Assert.IsInstanceOf<InvalidOperationException>(exception);
                },
                e => {
                    reported.TrySetResult(e);
                    return true;
                });
            });
        }

        [TestCase("Killed", typeof(RenderProcessKilledException))]
        [TestCase("OutOfMemory", typeof(RenderProcessOutOfMemoryException))]
        [TestCase("Crashed", typeof(RenderProcessCrashedException))]
        [Test(Description = "The way the process of the page ended decides the exception that is reported")]
        public async Task TerminationReasonDecidesTheException(string reasonName, Type expected) {
            var reason = (ProcessTerminationReason) Enum.Parse(typeof(ProcessTerminationReason), reasonName);
            var reported = new TaskCompletionSource<Exception>();
            await Run(async () => {
                await WithUnhandledExceptionHandling(async () => {
                    Owner.OnProcessTerminated(reason, "details of the end");

                    var exception = await reported.Task;
                    Assert.IsInstanceOf(expected, exception);
                    StringAssert.Contains("details of the end", exception.Message);
                },
                e => {
                    reported.TrySetResult(e);
                    return true;
                });
            });
        }

        [Test(Description = "More files dropped than the page declared when the drag started do not break the drop: only the declared ones are filled")]
        public async Task DropOfMoreFilesThanDeclaredIsClamped() {
            await Run(() => {
                string[] reported = null;
                TargetView.FilesDragging += paths => reported = paths;

                Owner.OnScriptMessage("{\"t\":\"filedrag\",\"count\":2}");
                Assert.DoesNotThrow(() => Owner.OnExternalFilesDropped(new[] { "a", "b", "c" }));

                CollectionAssert.AreEqual(new[] { "a", "b" }, reported);
                return Task.CompletedTask;
            });
        }
    }
}
