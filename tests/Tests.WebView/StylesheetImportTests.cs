using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tests.WebView {

    /// <summary>
    /// The rules of a stylesheet apply while the files it imports are still loading, as in Chromium: WebKit applies none of them until every
    /// import has loaded or failed, so NativeBridge.js moves the imports of a style element to style elements of their own. What the cascade
    /// gives is checked on both engines; where the imports are (out of the style element) only on macOS, where they are moved.
    /// </summary>
    public class StylesheetImportTests : WebViewTestBase {

        // longer than the tests wait, so the imports are still loading when they check
        private static readonly TimeSpan ImportDelay = TimeSpan.FromSeconds(5);

        [Test(Description = "The rules of a style element apply while the stylesheets it imports are still loading")]
        public async Task RulesApplyWhileTheImportsLoad() {
            await Run(async () => {
                using var server = new SlowServer(ImportDelay);
                await Load("<html><body><div class='a'>a</div></body></html>");

                await AddStyle($"@import url('{server.Url}theme.css'); @import url('{server.Url}font.css') screen; :root {{ --radius: 24px; }} .a {{ border-radius: var(--radius); }}");
                await Task.Delay(500);

                Assert.AreEqual("24px", await TargetView.EvaluateScript<string>("return getComputedStyle(document.querySelector('.a')).borderTopLeftRadius"));
            });
        }

        [Test(Description = "The imports of a style element keep their order, and are replaced when its text is")]
        public async Task ImportsKeepTheirOrderAndFollowTheText() {
            await Run(async () => {
                using var server = new SlowServer(ImportDelay);
                await Load("<html><body><div class='a'>a</div></body></html>");

                await AddStyle($"@import url('{server.Url}first.css'); @import url('{server.Url}second.css'); .a {{ color: red; }}");
                Assert.AreEqual("first.css,second.css", await ImportedFiles());
                await AssertImportsLeftInTheStyleOnWebKit(0, "the imports are still in the style element: its rules wait for them");

                // as the UI editor does when the url of a stylesheet changes
                await TargetView.EvaluateScript<bool>($"var style = document.getElementById('under-test'); style.replaceChild(document.createTextNode(\"@import url('{server.Url}third.css'); .a {{ color: blue; }}\"), style.firstChild); return true");
                Assert.AreEqual("third.css", await ImportedFiles());
                await AssertImportsLeftInTheStyleOnWebKit(0, "the imports of the new text are still in the style element");

                await TargetView.EvaluateScript<bool>("document.getElementById('under-test').remove(); return true");
                Assert.AreEqual("", await ImportedFiles());
            });
        }

        [Test(Description = "The @layer statements before the imports keep the order of the layers")]
        public async Task LayerStatementsKeepTheOrderOfTheLayers() {
            await Run(async () => {
                using var server = new SlowServer(ImportDelay);
                await Load("<html><body><div class='a'>a</div></body></html>");

                // theme is declared after base, so its rules win; were the import (which declares theme) moved alone, theme would come first
                await AddStyle($"@layer base, theme; @import url('{server.Url}theme.css') layer(theme); " +
                               "@layer theme { .a { color: rgb(0, 0, 255); } } @layer base { .a { color: rgb(255, 0, 0); } }");
                await Task.Delay(500);

                Assert.AreEqual("rgb(0, 0, 255)", await ColorOfA());
                await AssertImportsLeftInTheStyleOnWebKit(0, "the imports are still in the style element: its rules wait for them");
            });
        }

        [Test(Description = "A stylesheet inserted before a style element comes before the stylesheets that the style element imports too")]
        public async Task StylesheetInsertedBeforeComesBeforeTheImports() {
            await Run(async () => {
                await Load("<html><body><div class='a'>a</div></body></html>");

                // the import of the style element wins over the stylesheet inserted before it, as the rules of the style element itself do
                await AddStyle("@import url('data:text/css,.a%7Bcolor:rgb(0,128,0)%7D'); .b { color: rgb(0, 0, 0); }");
                await TargetView.EvaluateScript<bool>(
                    "var before = document.createElement('style'); before.textContent = '.a { color: rgb(255, 0, 0); }';" +
                    "document.head.insertBefore(before, document.getElementById('under-test')); return true");
                await Task.Delay(500);

                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA());
            });
        }

        [Test(Description = "A node that is not a stylesheet, inserted before a style element, does not make its imports load again")]
        public async Task NodeInsertedBeforeLeavesTheImportsApplied() {
            await Run(async () => {
                using var server = new SlowServer(TimeSpan.FromSeconds(1), ".a { color: rgb(0, 128, 0); }");
                await Load("<html><head><style>.a { color: rgb(255, 0, 0); }</style></head><body><div class='a'>a</div></body></html>");

                await AddStyle($"@import url('{server.Url}theme.css'); .b {{ color: rgb(0, 0, 0); }}");
                await Task.Delay(2000);
                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA(), "the import has loaded");

                // were the imports moved back next to the style element, WebKit would fetch them again, and the color of the page would come back meanwhile
                await TargetView.EvaluateScript<bool>(
                    "var style = document.getElementById('under-test');" +
                    "style.parentNode.insertBefore(document.createElement('meta'), style);" +
                    "style.parentNode.insertBefore(document.createComment('comment'), style);" +
                    "style.parentNode.insertBefore(document.createTextNode(' '), style); return true");
                await Task.Delay(300);

                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA());
            });
        }

        [Test(Description = "A style element moved right after it was added keeps its imports")]
        public async Task StyleMovedRightAfterItWasAddedKeepsItsImports() {
            await Run(async () => {
                await Load("<html><head><meta charset='utf-8'></head><body><div class='a'>a</div></body></html>");

                // added and moved in the same task: the observer sees it added, removed and added again
                await AddStyle("@import url('data:text/css,.a%7Bcolor:rgb(0,128,0)%7D'); .b { color: rgb(0, 0, 0); }",
                               then: "document.head.insertBefore(style, document.head.firstChild);");
                await Task.Delay(500);

                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA());
            });
        }

        [Test(Description = "The imports follow the text of a style element changed in place")]
        public async Task ImportsFollowTheTextChangedInPlace() {
            await Run(async () => {
                using var server = new SlowServer(ImportDelay);
                await Load("<html><body><div class='a'>a</div></body></html>");

                await AddStyle($"@import url('{server.Url}first.css'); .a {{ border-radius: 1px; }}");
                // as React updates the text of an element that only has text
                await TargetView.EvaluateScript<bool>(
                    $"document.getElementById('under-test').firstChild.data = \"@import url('{server.Url}second.css'); .a {{ border-radius: 24px; }}\"; return true");
                await Task.Delay(500);

                Assert.AreEqual("second.css", await ImportedFiles());
                Assert.AreEqual("24px", await TargetView.EvaluateScript<string>("return getComputedStyle(document.querySelector('.a')).borderTopLeftRadius"));
                await AssertImportsLeftInTheStyleOnWebKit(0, "the imports of the new text are still in the style element: its rules wait for them");
            });
        }

        [TestCase("style.disabled = true")]
        [TestCase("style.sheet.disabled = true")]
        [TestCase("style.media = 'print'")]
        [Test(Description = "The imports of a style element stop applying with it")]
        public async Task ImportsStopApplyingWithTheStyle(string change) {
            await Run(async () => {
                await Load("<html><body><div class='a'>a</div></body></html>");

                await AddStyle("@import url('data:text/css,.a%7Bcolor:rgb(0,128,0)%7D'); .b { color: rgb(0, 0, 0); }");
                await Task.Delay(500);
                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA(), "the import does not apply");

                await TargetView.EvaluateScript<bool>($"var style = document.getElementById('under-test'); {change}; return true");
                await Task.Delay(200);

                Assert.AreEqual("rgb(0, 0, 0)", await ColorOfA());
            });
        }

        [Test(Description = "The imports of a style element allowed by the nonce of a content security policy apply")]
        public async Task ImportsOfAStyleAllowedByANonceApply() {
            await Run(async () => {
                await Load("<html><head><meta http-equiv='Content-Security-Policy' content=\"style-src 'nonce-abc' data:\"></head><body><div class='a'>a</div></body></html>");

                await AddStyle("@import url('data:text/css,.a%7Bcolor:rgb(0,128,0)%7D'); .b { color: rgb(0, 0, 0); }", nonce: "abc");
                await Task.Delay(500);

                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA());
                await AssertImportsLeftInTheStyleOnWebKit(0, "the imports are still in the style element: its rules wait for them");
            });
        }

        [Test(Description = "The imports of a style element that a content security policy only allows by its text stay in it")]
        public async Task ImportsOfAStyleAllowedByItsHashStayInIt() {
            await Run(async () => {
                var css = "@import url('data:text/css,.a%7Bcolor:rgb(0,128,0)%7D'); .b { color: rgb(0, 0, 0); }";
                var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(css)));
                await Load($"<html><head><meta http-equiv='Content-Security-Policy' content=\"style-src 'sha256-{hash}' data:\"></head><body><div class='a'>a</div></body></html>");

                await AddStyle(css);
                await Task.Delay(500);

                // style elements of their own would not be allowed: the imports stay in the style element, which waits for them as before
                Assert.AreEqual("rgb(0, 128, 0)", await ColorOfA());
                await AssertImportsLeftInTheStyleOnWebKit(1, "the imports were moved out of the style element, to style elements the policy blocks");
            });
        }

        private Task<string> ColorOfA() => TargetView.EvaluateScript<string>("return getComputedStyle(document.querySelector('.a')).color");

        private Task<bool> AddStyle(string css, string nonce = null, string then = "") {
            var text = css.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var setNonce = nonce == null ? "" : $"style.setAttribute('nonce', '{nonce}');";
            return TargetView.EvaluateScript<bool>(
                $"var style = document.createElement('style'); style.id = 'under-test'; {setNonce} document.head.appendChild(style);" +
                $"style.appendChild(document.createTextNode(\"{text}\")); {then} return true");
        }

        private async Task AssertImportsLeftInTheStyleOnWebKit(int expected, string message) {
            if (OperatingSystem.IsMacOS()) {
                Assert.AreEqual(expected, await ImportsLeftInTheStyle(), message);
            }
        }

        private Task<int> ImportsLeftInTheStyle() {
            return TargetView.EvaluateScript<int>(
                "return Array.prototype.filter.call(document.getElementById('under-test').sheet.cssRules, function (r) { return r.type === 3; }).length");
        }

        // the files that the style elements of the page import, in document order (the mutation observer runs before the script that reads them)
        private Task<string> ImportedFiles() {
            return TargetView.EvaluateScript<string>(
                "return Array.prototype.slice.call(document.querySelectorAll('style')).map(function (s) { return s.sheet ? Array.prototype.slice.call(s.sheet.cssRules) : []; })" +
                ".reduce(function (all, rules) { return all.concat(rules); }, []).filter(function (r) { return r.type === 3; })" +
                ".map(function (r) { return r.href.substring(r.href.lastIndexOf('/') + 1); }).join(',')");
        }

        /// <summary>
        /// A local server that answers every request after a delay, with the stylesheet it was given (never cached), or with 404 without one: an import that is
        /// slow and missing, as a theme that imports a file the server does not have.
        /// </summary>
        private sealed class SlowServer : IDisposable {

            private readonly HttpListener listener = new HttpListener();

            public string Url { get; }

            public SlowServer(TimeSpan delay, string stylesheet = null) {
                var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                tcp.Stop();

                Url = $"http://127.0.0.1:{port}/";
                listener.Prefixes.Add(Url);
                listener.Start();
                Task.Run(async () => {
                    while (listener.IsListening) {
                        HttpListenerContext context;
                        try {
                            context = await listener.GetContextAsync();
                        } catch (Exception) {
                            return; // stopped
                        }
                        _ = Task.Run(async () => {
                            await Task.Delay(delay);
                            try {
                                if (stylesheet == null) {
                                    context.Response.StatusCode = 404;
                                    context.Response.Close();
                                } else {
                                    context.Response.ContentType = "text/css";
                                    context.Response.Headers["Cache-Control"] = "no-store";
                                    context.Response.Close(Encoding.UTF8.GetBytes(stylesheet), willBlock: false);
                                }
                            } catch (Exception) {
                                // the server was stopped meanwhile
                            }
                        });
                    }
                });
            }

            public void Dispose() {
                listener.Close();
            }
        }
    }
}
