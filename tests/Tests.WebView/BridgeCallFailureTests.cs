using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tests.WebView {

    // What the page gets when a call to a registered .net object does not succeed: its promise has to be rejected, never left waiting
    public class BridgeCallFailureTests : WebViewTestBase {

        private const string Failing = "DotNetObject";
        private const string Report = "DotNetSetResult";

        // like the tests of the registered objects in IsolatedJavascriptEvaluation: the objects are registered before the first page is loaded
        protected override Task AfterInitializeView() => Task.CompletedTask;

        // its json cannot be written: reading the property fails
        public sealed class Unserializable {
            public int Value => throw new InvalidOperationException("cannot be read");
        }

        // (the names are the ones of the other tests of the registered objects: a name like "Report" is not free in the page)
        // calls the object from the page and reports what the page saw
        private async Task<string> CallFromThePage(object failingTarget) {
            var outcome = new TaskCompletionSource<string>();
            RegisterJavascriptObject(Failing, failingTarget);
            RegisterJavascriptObject(Report, (Action<string>) (text => outcome.TrySetResult(text)));

            await RunScript(
                $"try {{ await {Failing}.invoke(); {Report}.invoke('resolved'); }} " +
                $"catch (e) {{ {Report}.invoke('rejected: ' + (e && e.message !== undefined ? e.message : e)); }}");

            return await outcome.Task;
        }

        // the page defines the proxy of an object that is not registered, or has a method the .net object does not have: the call must be rejected
        private async Task<string> CallDefinedOnlyInThePage(string pageObject, string method) {
            var outcome = new TaskCompletionSource<string>();
            RegisterJavascriptObject(Report, (Action<string>) (text => outcome.TrySetResult(text)));

            await RunScript(
                $"window.__rv.defineObject('{pageObject}', ['{method}']); " +
                $"try {{ await window['{pageObject}']['{method}'](); {Report}.invoke('resolved'); }} " +
                $"catch (e) {{ {Report}.invoke('rejected: ' + (e && e.message !== undefined ? e.message : e)); }}");

            return await outcome.Task;
        }

        [Test(Description = "A call to an object that is not registered rejects the call of the page")]
        public async Task UnknownObjectRejectsThePageCall() {
            await Run(async () => {
                var outcome = await CallDefinedOnlyInThePage("GhostObject", "boo");

                StringAssert.StartsWith("rejected:", outcome);
                StringAssert.Contains("GhostObject", outcome);
            });
        }

        [Test(Description = "A call to a method the registered object does not have rejects the call of the page")]
        public async Task UnknownMethodRejectsThePageCall() {
            await Run(async () => {
                RegisterJavascriptObject("HalfObject", (Action) (() => { }));
                var outcome = await CallDefinedOnlyInThePage("HalfObject", "missingMethod");

                StringAssert.StartsWith("rejected:", outcome);
                StringAssert.Contains("missingMethod", outcome);
            });
        }

        [Test(Description = "A method that throws rejects the call of the page with the message of the exception")]
        public async Task MethodThatThrowsRejectsThePageCall() {
            await Run(async () => {
                var outcome = await CallFromThePage((Action) (() => throw new InvalidOperationException("kaboom")));

                StringAssert.StartsWith("rejected:", outcome);
                StringAssert.Contains("kaboom", outcome);
            });
        }

        [Test(Description = "A task that fails rejects the call of the page with the message of its exception")]
        public async Task FaultedTaskRejectsThePageCall() {
            await Run(async () => {
                var outcome = await CallFromThePage((Func<Task>) (() => Task.FromException(new InvalidOperationException("task failed"))));

                StringAssert.StartsWith("rejected:", outcome);
                StringAssert.Contains("task failed", outcome);
            });
        }

        [Test(Description = "A task that is canceled rejects the call of the page")]
        public async Task CanceledTaskRejectsThePageCall() {
            await Run(async () => {
                var outcome = await CallFromThePage((Func<Task>) (() => Task.FromCanceled(new System.Threading.CancellationToken(true))));

                StringAssert.StartsWith("rejected:", outcome);
                StringAssert.Contains("canceled", outcome);
            });
        }

        [Test(Description = "A result that cannot be turned into json rejects the call of the page, with the type of the result in the message")]
        public async Task ResultThatCannotBeSerializedRejectsThePageCall() {
            await Run(async () => {
                var outcome = await CallFromThePage((Func<Unserializable>) (() => new Unserializable()));

                StringAssert.StartsWith("rejected:", outcome);
                StringAssert.Contains("cannot be read", outcome);
                StringAssert.Contains("result type", outcome);
            });
        }

        [Test(Description = "A method that succeeds still resolves the call (the failures above are not the only outcome)")]
        public async Task MethodThatSucceedsResolvesThePageCall() {
            await Run(async () => {
                var outcome = await CallFromThePage((Func<int>) (() => 1));

                Assert.AreEqual("resolved", outcome);
            });
        }
    }
}
