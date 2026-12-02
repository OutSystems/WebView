using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

namespace WebViewControl {

    public class GlobalSettings {

        private Color backgroundColor = Color.White;
        private bool persistCache;
        private bool enableErrorLogOnly;
        private bool enableVideoAutoplay = false; 
        private bool osrEnabled = false;
        private string userAgent;
        private string logFile;
        private string cachePath = Path.Combine(Path.GetTempPath(), "WebView" + Guid.NewGuid().ToString().Replace("-", null) + DateTime.UtcNow.Ticks);
        private readonly List<KeyValuePair<string, string>> commandLineSwitches = new();

        /// <summary>
        /// Use this method to pass flags to the browser. Only applied on Windows, where they are passed to the WebView2 browser process
        /// (the Chromium command line switches: https://peter.sh/experiments/chromium-command-line-switches/). Ignored on macOS.
        /// </summary>
        public void AddCommandLineSwitch(string key, string value) {
            EnsureNotLoaded(nameof(AddCommandLineSwitch));
            commandLineSwitches.Add(new KeyValuePair<string, string>(key, value));
        }
        
        public IEnumerable<KeyValuePair<string, string>> CommandLineSwitches => commandLineSwitches;

        /// <summary>
        /// Gets or sets the background color of the WebView control.
        /// Default is <see cref="Color.White"/>.
        /// Note: Transparent colors (alpha &lt; 255) are not supported.
        /// </summary>
        public Color BackgroundColor {
            get => backgroundColor;
            set {
                EnsureNotLoaded(nameof(BackgroundColor));
                backgroundColor = value;
            }
        }

        /// <summary>
        /// The folder of the browser data, only used on Windows (the user data folder of WebView2, which is deleted when the application
        /// exits unless <see cref="PersistCache"/> is set: then the data is kept in the local application data folder instead and
        /// this setting is not used). Ignored on macOS, where the system decides where the data is stored.
        /// </summary>
        public string CachePath {
            get => cachePath;
            set {
                EnsureNotLoaded(nameof(CachePath));
                cachePath = value;
            }
        }

        public bool PersistCache {
            get => persistCache;
            set {
                EnsureNotLoaded(nameof(PersistCache));
                persistCache = value;
            }
        }

        /// <summary>
        /// Not used by the native web views (kept for compatibility with the CefGlue based control).
        /// </summary>
        public bool EnableErrorLogOnly {
            get => enableErrorLogOnly;
            set {
                EnsureNotLoaded(nameof(EnableErrorLogOnly));
                enableErrorLogOnly = value;
            }
        }

        public string UserAgent {
            get => userAgent;
            set {
                EnsureNotLoaded(nameof(UserAgent));
                userAgent = value;
            }
        }

        /// <summary>
        /// Not used by the native web views (kept for compatibility with the CefGlue based control). See WEBVIEW_NATIVE_TRACE for diagnostics.
        /// </summary>
        public string LogFile {
            get => logFile;
            set {
                EnsureNotLoaded(nameof(LogFile));
                logFile = value;
            }
        }

        /// <summary>
        /// Not used by the native web views (kept for compatibility with the CefGlue based control, which could render off-screen).
        /// </summary>
        public bool OsrEnabled {
            get => osrEnabled;
            set {
                EnsureNotLoaded(nameof(OsrEnabled));
                osrEnabled = value;
            }
        }

        /// <summary>
        /// Set to true to enable video autoplay without requiring user interaction.
        /// This allows muted videos with the autoplay attribute to play automatically.
        /// Default is false for security and user experience considerations.
        /// </summary>
        public bool EnableVideoAutoplay {
            get => enableVideoAutoplay;
            set {
                EnsureNotLoaded(nameof(EnableVideoAutoplay));
                enableVideoAutoplay = value;
            }
        }

        /// <summary>
        /// True when the first web view has been created. From that point on the global settings are frozen.
        /// </summary>
        internal bool IsLoaded { get; set; }

        private void EnsureNotLoaded(string propertyName) {
            if (IsLoaded) {
                throw new InvalidOperationException($"Cannot set {propertyName} after WebView engine has been loaded");
            }
        }

        internal int GetRemoteDebuggingPort() {
#if REMOTE_DEBUG_SUPPORT
            var port = Environment.GetEnvironmentVariable("WEBVIEW_REMOTE_DEBUGGING_PORT");
            int.TryParse(port != null ? port : "", out var result);
            return result;
#else
            return 0;
#endif
        }
    }
}
