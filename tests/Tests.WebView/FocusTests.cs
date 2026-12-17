using System.Threading.Tasks;
using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class FocusTests : WebViewTestBase {

        protected override WebViewControl.WebView CreateView() => new FocusTrackingView();

        private sealed class FocusTrackingView : WebViewControl.WebView {

            public int LostFocusCount { get; private set; }

            protected override void OnLostFocus() => LostFocusCount++;
        }

        // The native side reports it (WebView2: MoveFocusRequested, when tab leaves the page), which needs real keyboard input to happen: this
        // covers what the view does with it.
        [Test(Description = "The keyboard navigation leaving the page raises OnLostFocus")]
        public async Task FocusLeavingThePageRaisesOnLostFocus() {
            await Run(() => {
                ((INativeBrowserOwner) TargetView).OnFocusLeft();

                Assert.AreEqual(1, ((FocusTrackingView) TargetView).LostFocusCount);
            });
        }
    }
}
