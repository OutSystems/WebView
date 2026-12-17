using System.Threading;

namespace WebViewControl.Native {

    /// <summary>
    /// Lets something happen only once, from any thread (the completion of a dialog or of a request that must not run twice).
    /// </summary>
    internal sealed class OnceOnly {

        private int entered;

        /// <summary>
        /// True the first time it is called, false afterwards.
        /// </summary>
        public bool TryEnter() => Interlocked.Exchange(ref entered, 1) == 0;
    }
}
