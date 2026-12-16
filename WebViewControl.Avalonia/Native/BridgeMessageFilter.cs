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
        /// Whether two addresses have the same origin (scheme, host and port). The addresses that have no host (data:, about:, file:...)
        /// have no origin to compare: each document is its own (the content of a data: address is the page, and a frame inside a page can have
        /// another one), so they are the same only when they are the very same address.
        /// </summary>
        public static bool IsSameOrigin(string source, string reference) {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(reference)) {
                return string.Equals(source, reference, StringComparison.Ordinal);
            }
            if (Uri.TryCreate(source, UriKind.Absolute, out var from) && Uri.TryCreate(reference, UriKind.Absolute, out var other)) {
                if (string.IsNullOrEmpty(from.Host) || string.IsNullOrEmpty(other.Host)) {
                    return string.Equals(source, reference, StringComparison.Ordinal);
                }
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
        /// Whether a message posted by a frame reaches the registered objects: only the documents of the origin of the top document are
        /// bridged (the frames of another origin cannot be trusted to call them), except for the drag of files, which is tracked in every frame
        /// that is trusted. The documents without an origin of their own (about:, data:) are never bridged.
        /// </summary>
        public static bool ShouldBridge(string message, string source, string topDocument, string[] applicationSchemes) {
            return (IsSameOrigin(source, topDocument) && !HasOpaqueOrigin(source)) || (IsFileDragMessage(message) && IsTrustedFrame(source, topDocument, applicationSchemes));
        }

        /// <summary>
        /// Whether the address is of a document that has no origin of its own (about: and data:): a frame of a third party page can create one
        /// with the very same address as the top document, so the address does not tell who posted.
        /// </summary>
        public static bool HasOpaqueOrigin(string source) {
            return Uri.TryCreate(source, UriKind.Absolute, out var uri)
                && (string.Equals(uri.Scheme, "about", StringComparison.OrdinalIgnoreCase) || string.Equals(uri.Scheme, "data", StringComparison.OrdinalIgnoreCase));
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
        /// Parses a message of the page. False when it is not valid JSON or not an object: the page can post anything.
        /// </summary>
        public static bool TryParseMessage(string json, out JsonDocument document) {
            document = null;
            if (json == null) {
                return false;
            }
            try {
                var parsed = JsonDocument.Parse(json);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object) {
                    parsed.Dispose();
                    return false;
                }
                document = parsed;
                return true;
            } catch (JsonException) {
                return false;
            }
        }

        /// <summary>
        /// Reads a string property of a message (false when it is missing or is not a string).
        /// </summary>
        public static bool TryGetString(JsonElement message, string name, out string value) {
            value = null;
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String) {
                return false;
            }
            value = element.GetString();
            return true;
        }

        /// <summary>
        /// Reads an integer property of a message (false when it is missing or is not an integer).
        /// </summary>
        public static bool TryGetInt32(JsonElement message, string name, out int value) {
            value = 0;
            return message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
        }

        /// <summary>
        /// Reads a boolean property of a message (false when it is missing or is not a boolean).
        /// </summary>
        public static bool TryGetBoolean(JsonElement message, string name, out bool value) {
            value = false;
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty(name, out var element) || (element.ValueKind != JsonValueKind.True && element.ValueKind != JsonValueKind.False)) {
                return false;
            }
            value = element.GetBoolean();
            return true;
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
