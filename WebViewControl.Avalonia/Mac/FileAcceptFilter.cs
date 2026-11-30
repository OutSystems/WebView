using System;
using System.Collections.Generic;

namespace WebViewControl.Native.Mac {

    /// <summary>
    /// The entries of the "accept" attribute of an &lt;input type="file"&gt;: file extensions (".png"), mime types ("image/png") and
    /// wildcard mime types ("image/*").
    /// </summary>
    internal sealed class FileAcceptFilter {

        // injected in every frame (the file inputs are in the iframe of the view, not in the main frame). WebKit does not tell the
        // "accept" of the input that opened the file panel, so it is reported when the input is clicked: the message is delivered
        // before the request to open the panel because both go through the same channel of the web content process.
        public const string MessageType = "fileAccept";

        public const string Script = @"
(function () {
    document.addEventListener('click', function (e) {
        var input = e.target;
        if (!input || input.tagName !== 'INPUT' || input.type !== 'file') {
            return;
        }
        try {
            window.webkit.messageHandlers.rvBridge.postMessage(JSON.stringify({ t: '" + MessageType + @"', accept: input.accept || '' }));
        } catch (err) {
            // ignore
        }
    }, true);
})();";

        public IReadOnlyList<string> Extensions { get; }

        public IReadOnlyList<string> MimeTypes { get; }

        public bool IsEmpty => Extensions.Count == 0 && MimeTypes.Count == 0;

        private FileAcceptFilter(List<string> extensions, List<string> mimeTypes) {
            Extensions = extensions;
            MimeTypes = mimeTypes;
        }

        public static FileAcceptFilter Parse(string accept) {
            var extensions = new List<string>();
            var mimeTypes = new List<string>();
            foreach (var entry in (accept ?? string.Empty).Split(',')) {
                var value = entry.Trim().ToLowerInvariant();
                if (value.Length == 0) {
                    continue;
                }
                if (value.StartsWith(".", StringComparison.Ordinal)) {
                    if (value.Length > 1) {
                        extensions.Add(value.Substring(1));
                    }
                } else if (value.Contains("/")) {
                    mimeTypes.Add(value);
                }
            }
            return new FileAcceptFilter(extensions, mimeTypes);
        }
    }
}
