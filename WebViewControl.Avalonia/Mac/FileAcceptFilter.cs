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
    var report = function (input) {
        try {
            window.webkit.messageHandlers.rvBridge.postMessage(JSON.stringify({ t: '" + MessageType + @"', accept: input.accept || '' }));
        } catch (err) {
            // ignore
        }
    };

    // a click on the input itself (e.g. through a label). For an input inside a shadow root the target of the event is the host of
    // the root: the real target is the first element of the composed path
    document.addEventListener('click', function (e) {
        var path = e.composedPath ? e.composedPath() : [];
        var input = path.length > 0 ? path[0] : e.target;
        if (input && input.tagName === 'INPUT' && input.type === 'file') {
            report(input);
        }
    }, true);

    // the pages open the chooser with input.click() from a button
    var originalClick = HTMLInputElement.prototype.click;
    HTMLInputElement.prototype.click = function () {
        if (this.type === 'file') {
            report(this);
        }
        return originalClick.apply(this, arguments);
    };
})();";

        public IReadOnlyList<string> Extensions { get; }

        public IReadOnlyList<string> MimeTypes { get; }

        public bool IsEmpty => Extensions.Count == 0 && MimeTypes.Count == 0;

        private FileAcceptFilter(List<string> extensions, List<string> mimeTypes) {
            Extensions = extensions;
            MimeTypes = mimeTypes;
        }

        /// <summary>
        /// Reads the message that <see cref="Script"/> posts when a file input is clicked. False when the message is anything else.
        /// </summary>
        public static bool TryReadMessage(string json, out FileAcceptFilter filter) {
            filter = null;
            try {
                using (var document = System.Text.Json.JsonDocument.Parse(json)) {
                    var root = document.RootElement;
                    if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
                        !root.TryGetProperty("t", out var type) || type.ValueKind != System.Text.Json.JsonValueKind.String || type.GetString() != MessageType) {
                        return false;
                    }
                    var accept = root.TryGetProperty("accept", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
                    filter = Parse(accept);
                    return true;
                }
            } catch (System.Text.Json.JsonException) {
                return false;
            }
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
