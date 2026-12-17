using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tests.WebView {

    // What the web view enforces in the pages through the script of the bridge (the settings of the frames)
    public class PageSettingsTests : WebViewTestBase {

        private const string Page = "<html><body><input id='file' type='file'><p>page</p></body></html>";

        private Task<bool> Prevented(string eventScript) =>
            TargetView.EvaluateScript<bool>(eventScript);

        [TestCase(true, true)]
        [TestCase(false, false)]
        [Test(Description = "The context menu of the page is suppressed only when the built-in menus are disabled")]
        public async Task ContextMenuFollowsTheSetting(bool disabled, bool expectedPrevented) {
            await Run(async () => {
                TargetView.DisableBuiltinContextMenus = disabled;
                await Load(Page);

                Assert.AreEqual(expectedPrevented, await Prevented(
                    "var e = new MouseEvent('contextmenu', { bubbles: true, cancelable: true }); document.body.dispatchEvent(e); return e.defaultPrevented;"));
            });
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [Test(Description = "The keys reach the page only when the keyboard input is not disabled")]
        public async Task KeyboardFollowsTheSetting(bool disabled, bool expectedReceived) {
            await Run(async () => {
                TargetView.IsKeyboardInputDisabled = disabled;
                await Load(Page);

                Assert.AreEqual(expectedReceived, await Prevented(
                    "window.keyReceived = false; document.addEventListener('keydown', function () { window.keyReceived = true; });" +
                    "document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'a', bubbles: true, cancelable: true })); return window.keyReceived;"));
            });
        }

        [Test(Description = "The file chooser of an input is not opened when the file dialogs are disabled")]
        public async Task FileDialogsAreSuppressed() {
            await Run(async () => {
                TargetView.DisableFileDialogs = true;
                await Load(Page);

                Assert.IsTrue(await Prevented(
                    "var e = new MouseEvent('click', { bubbles: true, cancelable: true }); document.getElementById('file').dispatchEvent(e); return e.defaultPrevented;"));
            });
        }
    }
}
