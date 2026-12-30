using NUnit.Framework;
using WebViewControl;
using WebViewControl.Native.Win;

namespace Tests.WebView {

    /// <summary>
    /// The browser arguments and the environment rules of the Windows backend are plain logic: they are checked on every OS (the live tests only run with a browser).
    /// </summary>
    public class WinBrowserArgumentsTests {

        private static readonly WinBrowser.EnvironmentKey Plain = new WinBrowser.EnvironmentKey(false);
        private static readonly WinBrowser.EnvironmentKey NoCertCheck = new WinBrowser.EnvironmentKey(true);

        [Test(Description = "The same origin policy of the browser is never turned off: IsSecurityDisabled serves the CORS header instead")]
        public void WebSecurityIsNeverDisabledInTheBrowser() {
            StringAssert.DoesNotContain("--disable-web-security", WinBrowser.BuildBrowserArguments(new GlobalSettings(), Plain, 0));
            StringAssert.DoesNotContain("--disable-web-security", WinBrowser.BuildBrowserArguments(new GlobalSettings(), NoCertCheck, 0));
        }

        [Test(Description = "Every environment has its own port, so two browser processes never share one")]
        public void EachEnvironmentHasItsOwnDebuggingPort() {
            StringAssert.Contains("--remote-debugging-port=9000", WinBrowser.BuildBrowserArguments(new GlobalSettings(), Plain, 9000));
            StringAssert.Contains("--remote-debugging-port=9001", WinBrowser.BuildBrowserArguments(new GlobalSettings(), NoCertCheck, 9000));
        }

        [Test(Description = "Without a port (not a remote debugging build) nothing is added")]
        public void NoDebuggingPortWithoutAPort() {
            StringAssert.DoesNotContain("remote-debugging-port", WinBrowser.BuildBrowserArguments(new GlobalSettings(), Plain, 0));
        }

        [Test(Description = "A remote-debugging-port switch of the application wins over the variable")]
        public void ApplicationDebuggingPortWins() {
            var settings = new GlobalSettings();
            settings.AddCommandLineSwitch("--remote-debugging-port", "1234");

            var arguments = WinBrowser.BuildBrowserArguments(settings, Plain, 9000);

            StringAssert.Contains("--remote-debugging-port=1234", arguments);
            StringAssert.DoesNotContain("--remote-debugging-port=9000", arguments);
        }

        [Test(Description = "The features that the application disables are merged with the one the control always disables")]
        public void DisabledFeaturesAreMerged() {
            var settings = new GlobalSettings();
            settings.AddCommandLineSwitch("disable-features", "Foo,Bar");

            var arguments = WinBrowser.BuildBrowserArguments(settings, Plain, 0);

            StringAssert.Contains("--disable-features=CalculateNativeWinOcclusion,Foo,Bar", arguments);
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(arguments, "--disable-features").Count);
        }

        [Test(Description = "A value with spaces is one argument: it is quoted, because the arguments are one string separated by spaces")]
        public void SwitchValueWithSpacesIsQuoted() {
            var settings = new GlobalSettings();
            settings.AddCommandLineSwitch("user-agent", "My App 1.0");

            StringAssert.Contains("--user-agent=\"My App 1.0\"", WinBrowser.BuildBrowserArguments(settings, Plain, 0));
        }

        [Test(Description = "A quote inside a value is escaped")]
        public void QuoteInsideASwitchValueIsEscaped() {
            var settings = new GlobalSettings();
            settings.AddCommandLineSwitch("some-switch", "a \"b\" c");

            StringAssert.Contains("--some-switch=\"a \\\"b\\\" c\"", WinBrowser.BuildBrowserArguments(settings, Plain, 0));
        }

        [Test(Description = "A value without spaces is left as it is")]
        public void SwitchValueWithoutSpacesIsNotQuoted() {
            var settings = new GlobalSettings();
            settings.AddCommandLineSwitch("lang", "pt-PT");

            StringAssert.Contains("--lang=pt-PT", WinBrowser.BuildBrowserArguments(settings, Plain, 0));
        }

        [Test(Description = "The user data folder of each environment has its own suffix")]
        public void EnvironmentsHaveTheirOwnFolders() {
            Assert.AreEqual(string.Empty, WinBrowser.GetFolderSuffix(Plain));
            Assert.AreEqual("-nocertcheck", WinBrowser.GetFolderSuffix(NoCertCheck));
        }

        [TestCase("WebView0123456789abcdef0123456789abcdef12345", true)]
        [TestCase("WebView0123456789abcdef0123456789abcdef12345-nosecurity", true, Description = "Left by a previous version")]
        [TestCase("WebView0123456789abcdef0123456789abcdef12345-nosecurity-nocertcheck", true)]
        [TestCase("MyAppData", false, Description = "A folder that the control did not generate is never deleted")]
        [TestCase("WebView", false)]
        public void OnlyTheGeneratedCacheFoldersAreStale(string name, bool expected) {
            Assert.AreEqual(expected, WinBrowser.IsGeneratedCacheFolderName(name));
        }

        [Test(Description = "The suffixes that the environments use are the ones the stale folder cleanup knows")]
        public void CleanupKnowsEverySuffix() {
            foreach (var key in new[] { Plain, NoCertCheck }) {
                Assert.IsTrue(WinBrowser.IsGeneratedCacheFolderName("WebView0123456789abcdef0123456789abcdef1" + WinBrowser.GetFolderSuffix(key)), WinBrowser.GetFolderSuffix(key));
            }
        }
    }
}
