using System;
using System.Text.Json;

namespace WebViewControl.Native {

    /// <summary>
    /// The decisions about the messages that the pages post to the native side (the pages are not trusted: a frame can post anything).
    /// </summary>
    internal static class BridgeMessageFilter {

        /// <summary>
        /// The most files that a single drag can report (the count is decided by the page).
        /// </summary>
        public const int MaxDraggedFiles = 10000;

        /// <summary>
        /// Whether two addresses have the same origin (scheme, host and port).
        /// </summary>
        public static bool IsSameOrigin(string source, string reference) {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(reference)) {
                return string.Equals(source, reference, StringComparison.Ordinal);
            }
            if (Uri.TryCreate(source, UriKind.Absolute, out var from) && Uri.TryCreate(reference, UriKind.Absolute, out var other)) {
                return string.Equals(from.Scheme, other.Scheme, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(from.Host, other.Host, StringComparison.OrdinalIgnoreCase)
                    && from.Port == other.Port;
            }
            return string.Equals(source, reference, StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether the address is served by the application itself (the schemes of the resources) or has the origin of the top document.
        /// A frame that is neither (a third party page, for instance) is not allowed to report drags and drops of files.
        /// </summary>
        public static bool IsTrustedFrame(string source, string topDocument, string[] applicationSchemes) {
            if (IsSameOrigin(source, topDocument)) {
                return true;
            }
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri)) {
                foreach (var scheme in applicationSchemes) {
                    if (string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase)) {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Whether the message is the one that reports that files are being dragged over the page.
        /// </summary>
        public static bool IsFileDragMessage(string message) {
            try {
                using (var document = JsonDocument.Parse(message)) {
                    return document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("t", out var type)
                        && type.ValueKind == JsonValueKind.String
                        && type.GetString() == "filedrag";
                }
            } catch (JsonException) {
                return false;
            }
        }

        /// <summary>
        /// Reads the number of files of a "filedrag" message. A count that is not plausible (missing, not a number, zero, negative) is
        /// refused, and a huge one is limited to <see cref="MaxDraggedFiles"/>.
        /// </summary>
        public static bool TryGetDraggedFileCount(JsonElement message, out int count) {
            count = 0;
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("count", out var element) || element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value <= 0) {
                return false;
            }
            count = Math.Min(value, MaxDraggedFiles);
            return true;
        }
    }
}
