using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WebViewControl.Native;

namespace WebViewControl {

    partial class WebView {

        private sealed class ScriptTask {

            public ScriptTask(string script, string functionName, bool awaitResult) {
                Script = script;
                FunctionName = functionName;
                if (awaitResult) {
                    Completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            public string Script { get; }

            /// <summary>
            /// Set when the caller stopped waiting (timeout): the script is not sent if it was not yet, and its result is not wanted.
            /// </summary>
            public volatile bool Abandoned;

            /// <summary>
            /// Set when the page refused the script because of its eval policy and it was sent again as it is.
            /// </summary>
            public bool Resent;

            /// <summary>
            /// Set when the script was sent compiled through eval (the page was not known to forbid it): only then can an eval error be the page's policy,
            /// and the script be sent again without side effects having run twice.
            /// </summary>
            public volatile bool Wrapped;

            /// <summary>
            /// The id the evaluation runs with, 0 while it was not sent.
            /// </summary>
            public int Id;

            /// <summary>
            /// We store the function name apart from the script and use it later in the exception details
            /// this prevents any params to be shown in the message because they can contain sensitive information
            /// </summary>
            public string FunctionName { get; }

            /// <summary>
            /// Null when the result of the script is not awaited.
            /// </summary>
            public TaskCompletionSource<string> Completion { get; }
        }

        // scripts wait until the javascript context of the document exists. Both collections are guarded by the pendingScripts lock.
        private readonly Queue<ScriptTask> pendingScripts = new Queue<ScriptTask>();

        // why the native web view could not be created (guarded by pendingScripts): the scripts that come after it fail with the same reason
        // instead of waiting for a web view that is not coming, until the timeout and with a message that hides the cause
        private Exception creationFailure;
        private readonly Dictionary<int, ScriptTask> runningEvaluations = new Dictionary<int, ScriptTask>();

        // the scripts executed without waiting for their result that were compiled with eval, in the order they were sent: the page refuses
        // them when a policy that forbids eval comes in force before they run, and they are then sent again. The page reports nothing when
        // the compilation succeeds, so a script is forgotten once the page reports on a script sent after it (the page runs them in order),
        // or when the context is released. A script the page did not report on is never forgotten (its compilation error would be lost): once
        // MaxSentExecutions wait, the next ones are sent untracked (id 0), so their errors are reported, and a refused one is not sent again.
        private readonly Queue<ScriptTask> sentExecutions = new Queue<ScriptTask>();
        private const int MaxSentExecutions = 256;
        private int nextEvaluationId = 1;
        private bool flushScheduled;

        // true when the javascript context of the current document is available. Only accessed in the UI thread.
        private bool contextReady;

        private readonly Dictionary<string, NativeObject> nativeObjects = new Dictionary<string, NativeObject>();
        private readonly HashSet<string> pendingBinds = new HashSet<string>();

        private static readonly TimeSpan DefaultSynchronousWaitTimeout = TimeSpan.FromSeconds(60);

        // ---- native objects ------------------------------------------------------------------------------------------

        /// <summary>
        /// Registers an object with the specified name in the window context of the browser
        /// </summary>
        /// <param name="name">Name of the object that will be available on the JS window context.</param>
        /// <param name="objectToBind">.Net object instance that will be bound to the JS proxy object.</param>
        /// <param name="interceptCall">Optional method that allows intercepting every call.</param>
        /// <returns>True if the object was registered or false if the object was already registered before</returns>
        public bool RegisterJavascriptObject(string name, object objectToBind, Func<Func<object>, object> interceptCall = null) {
            if (interceptCall == null) {
                interceptCall = target => target();
            }
            return InnerRegisterJavascriptObject(name, objectToBind, interceptCall);
        }

        /// <summary>
        /// Registers an object with the specified name in the window context of the browser.
        /// Use this overload with async interceptor methods.
        /// </summary>
        /// <param name="name">Name of the object that will be available on the JS window context.</param>
        /// <param name="objectToBind">.Net object instance that will be bound to the JS proxy object.</param>
        /// <param name="interceptCall">Async method that allows intercepting every call.</param>
        /// <returns>True if the object was registered or false if the object was already registered before</returns>
        public bool RegisterJavascriptObject(string name, object objectToBind, Func<Func<object>, Task<object>> interceptCall) {
            return InnerRegisterJavascriptObject(name, objectToBind, target => interceptCall(target));
        }

        private bool InnerRegisterJavascriptObject(string name, object objectToBind, Func<Func<object>, object> interceptCall) {
            var nativeObject = new NativeObject(name, objectToBind, TrackPendingCalls(interceptCall));

            lock (nativeObjects) {
                if (nativeObjects.ContainsKey(name)) {
                    return false;
                }
                nativeObjects.Add(name, nativeObject);
            }

            RunInUI(() => {
                if (isDisposing || !contextReady) {
                    return; // the object is defined when the context is created
                }
                if (pendingBinds.Remove(name)) {
                    ConfirmBind(nativeObject);
                } else {
                    DefineNativeObject(nativeObject);
                }
            });

            return true;
        }

        /// <summary>
        /// Unregisters an object with the specified name in the window context of the browser
        /// </summary>
        public void UnregisterJavascriptObject(string name) {
            lock (nativeObjects) {
                nativeObjects.Remove(name);
            }

            RunInUI(() => {
                if (!isDisposing && contextReady) {
                    browser.RunScript($"window.__rv.undefineObject({JavascriptSerializer.Serialize(name)})");
                }
            });
        }

        private Func<Func<object>, object> TrackPendingCalls(Func<Func<object>, object> interceptCall) {
            return target => {
                if (isDisposing) {
                    return null;
                }

                var isAsync = false;
                try {
                    JavascriptPendingCalls.AddCount();

                    if (isDisposing) {
                        // check again, to avoid concurrency problems with dispose
                        return null;
                    }

                    var result = interceptCall(target);
                    if (result is Task task) {
                        task.ContinueWith(t => JavascriptPendingCalls.Signal());
                        isAsync = true;
                    }

                    return result;
                } catch (InvalidOperationException) when (isDisposing) {
                    return null;
                } finally {
                    if (!isAsync) {
                        try {
                            JavascriptPendingCalls.Signal();
                        } catch (InvalidOperationException) {
                            // disposed
                        }
                    }
                }
            };
        }

        private void DefineNativeObject(NativeObject nativeObject) {
            browser.RunScript($"window.__rv.defineObject({JavascriptSerializer.Serialize(nativeObject.Name)},{JavascriptSerializer.Serialize(nativeObject.MethodNames.ToArray())})");
        }

        private void ConfirmBind(NativeObject nativeObject) {
            DefineNativeObject(nativeObject);
            browser.RunScript($"window.__rv.bound({JavascriptSerializer.Serialize(nativeObject.Name)},true)");
        }

        private void HandleBindRequest(string name) {
            NativeObject nativeObject;
            lock (nativeObjects) {
                nativeObjects.TryGetValue(name, out nativeObject);
            }

            if (nativeObject != null) {
                ConfirmBind(nativeObject);
            } else {
                // the object might still be registered, answer when that happens
                pendingBinds.Add(name);
            }
        }

        // identifies the document that is loaded: the ids of the calls restart in every document, so a result that is delivered
        // after a navigation must not reach a call of the new document
        private int documentGeneration;

        // The calls of the page run in a thread that is not the UI thread, one after the other in the order the page made them, so slow
        // handlers do not block the UI and the results that go through it. Because of that order, a handler that blocks waiting for a script that calls
        // another registered method (WaitForResult on a script that awaits window.obj.method()) holds that inner call back until the wait times out:
        // synchronous handlers must not wait on scripts that call back into .NET (return a Task instead, which frees the queue).
        private readonly object nativeCallsLock = new object();
        private Task nativeCallsQueue = Task.CompletedTask;

        private void EnqueueNativeCall(Action action) {
            lock (nativeCallsLock) {
                nativeCallsQueue = nativeCallsQueue.ContinueWith(_ => {
                    try {
                        action();
                    } catch (Exception e) {
                        // must not break the calls that follow
                        NativeTrace.Write("a call from the page failed: " + e);
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        private void HandleNativeCall(int callId, string objectName, string methodName, string argumentsJson) {
            var generation = Volatile.Read(ref documentGeneration);
            EnqueueNativeCall(() => {
                // A call runs even when the document that made it is gone meanwhile (a page that saves and then reloads: the save must happen).
                // Only its answer is for that document, and it is dropped (see ResolveNativeCall / RejectNativeCall).
                if (isDisposing) {
                    return;
                }
                if (generation != Volatile.Read(ref documentGeneration)) {
                    NativeTrace.Write($"call {callId} from page: {objectName}.{methodName} runs after its document is gone");
                }
                HandleNativeCallInQueue(generation, callId, objectName, methodName, argumentsJson);
            });
        }

        private void HandleNativeCallInQueue(int generation, int callId, string objectName, string methodName, string argumentsJson) {
            NativeObject nativeObject;
            lock (nativeObjects) {
                nativeObjects.TryGetValue(objectName ?? "", out nativeObject);
            }

            if (nativeObject == null) {
                RejectNativeCall(generation, callId, $"Object named {objectName} was not found. Make sure it was registered before.");
                return;
            }

            if (!nativeObject.TryGetMethod(methodName, out var method)) {
                RejectNativeCall(generation, callId, $"Object does not have a {methodName} method.");
                return;
            }

            var tracking = NativeWatchdog.Track($"call from page {objectName}.{methodName}");
            var trackingHandedOver = false; // an asynchronous call keeps being tracked until it completes
            try {
                trackingHandedOver = HandleNativeCallTracked(callId, objectName, methodName, argumentsJson, nativeObject, method, generation, tracking);
            } finally {
                if (!trackingHandedOver) {
                    tracking.Dispose();
                }
            }
        }

        /// <returns>Whether the tracking of the call went on with an asynchronous call (the call disposes it when it completes).</returns>
        private bool HandleNativeCallTracked(int callId, string objectName, string methodName, string argumentsJson, NativeObject nativeObject, NativeMethod method, int generation, IDisposable tracking) {
            NativeTrace.Write($"call {callId} from page: {objectName}.{methodName}");
            object result;
            try {
                var arguments = method.ConvertArguments(argumentsJson);
                result = nativeObject.InterceptCall(() => {
                    try {
                        return method.Invoke(nativeObject.Target, arguments);
                    } catch (Exception e) {
                        // runs where the interceptor decides (possibly another thread): the page only sees the message
                        NativeTrace.Write($"call {callId} {objectName}.{methodName} threw: {e}");
                        throw;
                    }
                });
            } catch (Exception e) {
                NativeTrace.Write($"call {callId} {objectName}.{methodName} failed: {e}");
                RejectNativeCall(generation, callId, e.Message);
                return false;
            }

            if (result is Task task) {
                task.ContinueWith(t => RunInUI(() => {
                    tracking.Dispose();
                    if (generation != documentGeneration) {
                        NativeTrace.Write($"call {callId} dropped: its document is gone");
                        return;
                    }
                    CompleteNativeCall(generation, callId, t);
                }), TaskScheduler.Default);
                return true;
            }

            RunInUI(() => {
                if (generation != documentGeneration) {
                    NativeTrace.Write($"call {callId} dropped: its document is gone");
                    return;
                }
                ResolveNativeCall(generation, callId, result);
            });
            return false;
        }

        private void CompleteNativeCall(int generation, int callId, Task task) {
            if (task.IsFaulted) {
                RejectNativeCall(generation, callId, (task.Exception.InnerExceptions.FirstOrDefault() ?? task.Exception).Message);
            } else if (task.IsCanceled) {
                RejectNativeCall(generation, callId, "The task was canceled");
            } else {
                ResolveNativeCall(generation, callId, GetTaskResult(task));
            }
        }

        private static object GetTaskResult(Task task) {
            var taskType = task.GetType();
            if (!taskType.IsGenericType) {
                return null;
            }
            var result = taskType.GetProperty("Result")?.GetValue(task);
            return result?.GetType().Name == "VoidTaskResult" ? null : result;
        }

        // The answer of a call is only for the document that made it, and only while the view lives and its context exists
        private bool IsStaleDocument(int generation) => isDisposing || !contextReady || generation != documentGeneration;

        // The ids of the calls restart in every document, so an answer is only sent to the document that made the call
        // (generation), whatever the state of the current one.
        private void ResolveNativeCall(int generation, int callId, object result) {
            if (IsStaleDocument(generation)) {
                return;
            }
            string json;
            try {
                json = NativeJson.Serialize(result);
            } catch (Exception e) {
                NativeTrace.Write($"serializing the result of call {callId} ({result?.GetType().FullName}) failed: {e}");
                RejectNativeCall(generation, callId, $"{e.Message} (result type: {result?.GetType().FullName})");
                return;
            }
            NativeTrace.Write($"call {callId} resolved: {(json.Length > 120 ? json.Substring(0, 120) + "..." : json)}");
            RunInUI(() => {
                if (!IsStaleDocument(generation)) {
                    browser.RunScript($"window.__rv.resolve({callId},{json})");
                }
            });
        }

        private void RejectNativeCall(int generation, int callId, string message) {
            if (IsStaleDocument(generation)) {
                return;
            }
            RunInUI(() => {
                if (!IsStaleDocument(generation)) {
                    browser.RunScript($"window.__rv.reject({callId},{JavascriptSerializer.Serialize(message)})");
                }
            });
        }

        // ---- messages from the page ----------------------------------------------------------------------------------

        void INativeBrowserOwner.OnExternalDragEntered(string[] filePaths, string text) {
            if (isDisposing) {
                return;
            }

            if (filePaths != null && filePaths.Length > 0) {
                FilesDragging?.Invoke(filePaths);
            }

            if (!string.IsNullOrEmpty(text)) {
                TextDragging?.Invoke(text);
            }
        }

        // the paths of the files dragged from outside, shared with who was told about the drag: they are only known when the files are dropped
        private string[] draggedFilePaths;

        void INativeBrowserOwner.OnExternalFilesDropped(string[] filePaths) {
            var paths = draggedFilePaths;
            draggedFilePaths = null;
            if (paths == null) {
                return;
            }
            Array.Copy(filePaths, paths, Math.Min(filePaths.Length, paths.Length));
        }

        void INativeBrowserOwner.OnScriptMessage(string json) {
            if (isDisposing) {
                return;
            }

            NativeTrace.Write("message from page: " + (json.Length > 300 ? json.Substring(0, 300) + "..." : json));

            // (the page is not trusted: a message that is not what the bridge posts is dropped, it must not become an exception of the host)
            if (!BridgeMessageFilter.TryParseMessage(json, out var document)) {
                NativeTrace.Write("message from page dropped: it is not a JSON object");
                return;
            }

            using (document) {
                var message = document.RootElement;
                if (!BridgeMessageFilter.TryGetString(message, "t", out var type)) {
                    NativeTrace.Write("message from page dropped: it has no type");
                    return;
                }

                // a missing field is "", the text of an error or of the console can be anything
                string Text(string name) => BridgeMessageFilter.TryGetString(message, name, out var text) ? text : string.Empty;

                switch (type) {
                    case "ctx":
                        // (only a page that says so forbids eval)
                        pageForbidsEval = BridgeMessageFilter.TryGetBoolean(message, "eval", out var evalAllowed) && !evalAllowed;
                        HandleContextCreated();
                        break;
                    case "call":
                        if (BridgeMessageFilter.TryGetInt32(message, "id", out var callId) &&
                            BridgeMessageFilter.TryGetString(message, "obj", out var objectName) &&
                            BridgeMessageFilter.TryGetString(message, "method", out var methodName) &&
                            BridgeMessageFilter.TryGetString(message, "args", out var arguments)) {
                            HandleNativeCall(callId, objectName, methodName, arguments);
                        } else {
                            NativeTrace.Write("call from page dropped: it is malformed");
                        }
                        break;
                    case "filedrag":
                        // the paths are filled in when the files are dropped
                        // (the count is decided by the page: ignore what is not plausible)
                        if (BridgeMessageFilter.TryGetDraggedFileCount(message, out var count)) {
                            draggedFilePaths = new string[count];
                            Array.Fill(draggedFilePaths, string.Empty);
                            ((INativeBrowserOwner)this).OnExternalDragEntered(draggedFilePaths, null);
                        }
                        break;
                    case "evalblocked":
                        // the policy of the page (a meta tag, in force after the first script) refuses what is compiled with eval
                        pageForbidsEval = true;
                        break;
                    case "bind":
                        if (BridgeMessageFilter.TryGetString(message, "name", out var bindName)) {
                            HandleBindRequest(bindName);
                        } else {
                            NativeTrace.Write("bind from page dropped: it is malformed");
                        }
                        break;
                    case "res":
                        HandleScriptResult(message);
                        break;
                    case "jserr":
                        // "frame" is only sent for an error of a frame: it is the name that the page gave to the frame (a name of the page, so limited)
                        var errorFrameName = Text("frame");
                        ForwardUnhandledAsyncException(CreateJavascriptException(Text("name"), Text("message"), Text("stack"), null), frameName: errorFrameName.Length > 200 ? errorFrameName.Substring(0, 200) : errorFrameName);
                        break;
                    case "f12":
                        if (AllowDeveloperTools) {
                            ToggleDeveloperTools();
                        }
                        break;
                    case "console":
                        NativeTrace.Write($"[js {Text("level")}] {Text("text")}");
                        break;
                }
            }
        }

        private void HandleScriptResult(JsonElement message) {
            if (!BridgeMessageFilter.TryGetInt32(message, "id", out var id) || !BridgeMessageFilter.TryGetBoolean(message, "ok", out var success)) {
                NativeTrace.Write("result from page dropped: it is malformed");
                return;
            }
            // (a malformed message must not leave the evaluation waiting: "v" can be missing)
            message.TryGetProperty("v", out var value);

            if (id == 0) {
                // a script that was executed without waiting for the result has failed
                if (!success) {
                    ForwardUnhandledAsyncException(CreateScriptException(value, message), frameName: string.Empty);
                }
                return;
            }

            ScriptTask task;
            ScriptTask execution = null;
            lock (pendingScripts) {
                // the page ran the scripts sent before this one
                while (sentExecutions.Count > 0 && sentExecutions.Peek().Id < id) {
                    sentExecutions.Dequeue();
                }
                if (sentExecutions.Count > 0 && sentExecutions.Peek().Id == id) {
                    execution = sentExecutions.Dequeue();
                }
                task = execution;
                if (task == null && !runningEvaluations.Remove(id, out task)) {
                    return;
                }
            }

            // only a script that could not be compiled is sent again: one that threw an EvalError itself has run, and must not run twice
            if (!success && task.Wrapped && !task.Resent && !isDisposing && BridgeMessageFilter.TryGetBoolean(message, "c", out var compiling) && compiling &&
                value.ValueKind == JsonValueKind.Object && BridgeMessageFilter.TryGetString(value, "name", out var errorName) && errorName == "EvalError") {
                // the page forbids eval and the context did not say so (see "evalblocked"): the script is sent again, without it
                pageForbidsEval = true;
                task.Resent = true;
                lock (pendingScripts) {
                    // (checked again under the lock: a disposal that started meanwhile already drained the queue, nothing would complete the task)
                    if (!isDisposing) {
                        pendingScripts.Enqueue(task);
                        task = null;
                    }
                }
                if (task == null) {
                    FlushScripts();
                } else {
                    task.Completion?.TrySetResult(null);
                }
                return;
            }

            if (execution != null) {
                // a script executed without waiting for the result could not be compiled
                if (!success) {
                    ForwardUnhandledAsyncException(CreateScriptException(value, message), frameName: string.Empty);
                }
                return;
            }

            if (success) {
                task.Completion.TrySetResult(value.ValueKind == JsonValueKind.String ? value.GetString() : null);
            } else {
                task.Completion.TrySetException(CreateScriptException(value, message));
            }
        }

        private static Exception CreateScriptException(JsonElement error, JsonElement message) {
            var functionName = message.TryGetProperty("fn", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString() : null;
            if (error.ValueKind != JsonValueKind.Object) {
                return CreateJavascriptException("Error", "The script failed", string.Empty, functionName);
            }
            string Text(string name) => error.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : string.Empty;
            return CreateJavascriptException(Text("name"), Text("message"), Text("stack"), functionName);
        }

        // ---- javascript context lifecycle ----------------------------------------------------------------------------

        private void HandleContextCreated() {
            if (contextReady) {
                // a new document without the previous one being reported as gone
                HandleContextReleased();
            }

            contextReady = true;
            Interlocked.Increment(ref documentGeneration);

            ApplyDocumentSettings();

            NativeObject[] objects;
            lock (nativeObjects) {
                objects = nativeObjects.Values.ToArray();
            }
            foreach (var nativeObject in objects) {
                DefineNativeObject(nativeObject);
            }

            FlushScripts();

            ExecuteWithAsyncErrorHandling(() => JavascriptContextCreated?.Invoke(string.Empty));
        }

        private void HandleContextReleased() {
            if (!contextReady) {
                return;
            }

            contextReady = false;
            Interlocked.Increment(ref documentGeneration);
            pendingBinds.Clear();

            // the scripts that were running on the previous document will not complete: the callers are told, a default value would look like a result
            AbortRunningEvaluations(new JavascriptException("ContextReleased", "The page was navigated away or its process ended while the script was running"));

            ExecuteWithAsyncErrorHandling(() => JavascriptContextReleased?.Invoke(string.Empty));
        }

        private void ApplyDocumentSettings() {
            RunInUI(() => {
                if (isDisposing || !contextReady) {
                    return;
                }

                string Flag(bool value) => value ? "true" : "false";

                browser.RunScript($"window.__rv.setKeyboardDisabled({Flag(isKeyboardInputDisabled)});" +
                                  $"window.__rv.setContextMenuDisabled({Flag(disableBuiltinContextMenus)});" +
                                  $"window.__rv.setFileDialogsDisabled({Flag(disableFileDialogs)});" +
                                  $"window.__rv.setDeveloperKeysEnabled({Flag(AllowDeveloperTools)});" +
                                  $"window.__rv.setTrace({Flag(NativeTrace.Enabled)});");
            });
        }

        /// <param name="error">Why the evaluations do not complete. Null when the view is being disposed: nothing is waiting for them then, they complete with the default value.</param>
        private void AbortRunningEvaluations(Exception error = null) {
            ScriptTask[] running;
            lock (pendingScripts) {
                running = runningEvaluations.Values.ToArray();
                runningEvaluations.Clear();
                sentExecutions.Clear();
            }
            foreach (var task in running) {
                if (error != null) {
                    task.Completion.TrySetException(error);
                } else {
                    task.Completion.TrySetResult(null);
                }
            }
        }

        /// <summary>
        /// The native web view could not be created: the scripts that wait for it fail with the reason, instead of waiting forever.
        /// </summary>
        private void FailPendingWork(Exception error) {
            // the failure is set in the same lock as the drain: a script queued in between would wait for a web view that is not coming
            var pending = DrainPendingScripts(() => creationFailure = error);
            foreach (var task in pending) {
                task.Completion?.TrySetException(error);
            }
            AbortRunningEvaluations(error);
        }

        /// <summary>
        /// The scripts that were not sent yet fail with <paramref name="error"/> (the ones that do not wait for a result are dropped).
        /// </summary>
        private void FailQueuedScripts(Exception error) {
            var pending = DrainPendingScripts();
            if (pending.Length > 0) {
                NativeTrace.Write($"{pending.Length} scripts that were not sent yet are dropped: {error.Message}");
            }
            foreach (var task in pending) {
                task.Completion?.TrySetException(error);
            }
        }

        private void ClearCreationFailure() {
            lock (pendingScripts) {
                creationFailure = null;
            }
        }

        private ScriptTask[] DrainPendingScripts(Action underLock = null) {
            lock (pendingScripts) {
                underLock?.Invoke();
                var pending = pendingScripts.ToArray();
                pendingScripts.Clear();
                return pending;
            }
        }

        private void AbortPendingScripts() {
            var pending = DrainPendingScripts();
            foreach (var task in pending) {
                task.Completion?.TrySetResult(null);
            }
            AbortRunningEvaluations();
        }

        // ---- script execution ----------------------------------------------------------------------------------------

        private ScriptTask QueueScript(string script, string functionName, bool awaitResult) {
            ScriptTask task;
            lock (pendingScripts) {
                if (isDisposing) {
                    return null;
                }
                task = new ScriptTask(script, functionName, awaitResult);
                if (creationFailure != null) {
                    // (a script that does not wait for a result has nobody to tell: the failure was already reported)
                    task.Completion?.TrySetException(creationFailure);
                    return task;
                }
                pendingScripts.Enqueue(task);
                if (flushScheduled) {
                    return task;
                }
                flushScheduled = true;
            }

            // scripts queued in sequence are sent to the browser together
            UIThread.Post(FlushScripts);
            return task;
        }

        /// <summary>
        /// Sends the queued scripts to the browser, if the javascript context is available. Must be called in the UI thread.
        /// </summary>
        private void FlushScripts() {
            // queue order is kept. Each script is sent on its own: a syntax error is raised when the source is parsed, where no try/catch can
            // reach it, and takes everything sent with it (the awaited call would never complete); sent apart, the platform reports it to the
            // script that caused it
            var toSend = new List<(string Script, int Id, string FunctionName)>();

            lock (pendingScripts) {
                flushScheduled = false;

                if (!contextReady || isDisposing || !browser.IsCreated) {
                    return;
                }

                while (pendingScripts.Count > 0) {
                    var task = pendingScripts.Dequeue();
                    if (task.Abandoned) {
                        continue;
                    }
                    if (task.Completion == null) {
                        // (an id is only needed to send the script again if the page refuses to compile it: see sentExecutions)
                        var id = pageForbidsEval || sentExecutions.Count >= MaxSentExecutions ? 0 : nextEvaluationId++;
                        task.Id = id;
                        if (id != 0) {
                            sentExecutions.Enqueue(task);
                        }
                        toSend.Add((WrapScriptToExecute(id, task), 0, task.FunctionName));
                    } else {
                        var id = nextEvaluationId++;
                        task.Id = id;
                        runningEvaluations.Add(id, task);
                        toSend.Add((WrapScriptToEvaluate(id, task), id, task.FunctionName));
                    }
                }
            }

            foreach (var (script, id, functionName) in toSend) {
                browser.RunScript(script, error => HandleScriptParseError(id, functionName, error));
            }
        }

        /// <summary>
        /// The platform refused to run the script (it could not be parsed), so it never got to report back through the bridge.
        /// </summary>
        private void HandleScriptParseError(int id, string functionName, string error) {
            var exception = CreateJavascriptException("SyntaxError", error, string.Empty, functionName);
            if (id == 0) {
                ForwardUnhandledAsyncException(exception, frameName: string.Empty);
                return;
            }

            ScriptTask task;
            lock (pendingScripts) {
                if (!runningEvaluations.Remove(id, out task)) {
                    return;
                }
            }
            task.Completion.TrySetException(exception);
        }

        // The script is compiled apart (indirect eval) instead of being pasted in the text sent to the page, for two reasons:
        //  - a syntax error is then raised where the try/catch below reaches it, and is reported through the bridge with its own message
        //    (the platforms do not all tell the caller that a script could not be parsed, the call would end in a timeout);
        //  - the sourceURL gives the functions of the script the url of the page in the stack traces, instead of <anonymous> (v8).
        // The script is placed in the first line, so that the line numbers of the stack are the ones of the script.
        // A page whose content security policy does not allow eval fails every script compiled that way: for it the function is sent as it
        // is (a syntax error is then reported by the platform, as it is for a script that could not be parsed, and the stack has no sourceURL).
        private bool pageForbidsEval;

        private string CompileScript(ScriptTask task) {
            var script = task.Script;
            task.Wrapped = !pageForbidsEval;
            return pageForbidsEval
                ? "(function(){" + script + Environment.NewLine + "})"
                : "(0,eval)(" + JavascriptSerializer.Serialize("(function(){" + script + Environment.NewLine + "})") + "+\"\\n//# sourceURL=\"+location.href)";
        }

        // the compilation is reported apart (its failure is marked, the last argument of fail): only a script that could not be compiled may
        // be sent again, an error thrown by the script itself is its result
        private string CompileOrFail(int id, ScriptTask task) =>
            "var f;try{f=" + CompileScript(task) + "}catch(e){window.__rv.fail(" + id + ",e," + JavascriptSerializer.Serialize(task.FunctionName) + ",true);return}";

        // id: the id under which a compilation failure is reported, 0 when the script is not tracked (its errors are unhandled exceptions)
        private string WrapScriptToExecute(int id, ScriptTask task) =>
            "(function(){" + CompileOrFail(id, task) + "try{f.call(window)}catch(e){window.__rv.fail(0,e," + JavascriptSerializer.Serialize(task.FunctionName) + ")}})();";

        // the script is the body of a function, so it can return a value (that can also be a promise)
        private string WrapScriptToEvaluate(int id, ScriptTask task) =>
            "(function(){" + CompileOrFail(id, task) + "try{var r=f.call(window);" +
            "Promise.resolve(r).then(function(v){window.__rv.reply(" + id + ",v)},function(e){window.__rv.fail(" + id + ",e," + JavascriptSerializer.Serialize(task.FunctionName) + ")})" +
            "}catch(e){window.__rv.fail(" + id + ",e," + JavascriptSerializer.Serialize(task.FunctionName) + ")}})();";

        private async Task<T> EvaluateScriptInternal<T>(string script, string functionName, string frameName, TimeSpan? timeout) {
            ThrowIfNotMainFrame(frameName);

            var scriptTask = QueueScript(script, functionName, awaitResult: true);
            if (scriptTask == null) {
                return default; // disposing
            }

            using (NativeWatchdog.Track($"script evaluation {functionName ?? "(script)"} (javascript context {(contextReady ? "ready" : "NOT created yet")})")) {
                return await AwaitEvaluation<T>(scriptTask, timeout).ConfigureAwait(false);
            }
        }

        private async Task<T> AwaitEvaluation<T>(ScriptTask scriptTask, TimeSpan? timeout) {
            // a script that never reports back (a syntax error that the platform swallows, a document that never answers) must not leave the caller waiting forever
            var effectiveTimeout = timeout ?? DefaultScriptsExecutionTimeout ?? DefaultSynchronousWaitTimeout;
            try {
                await scriptTask.Completion.Task.WaitAsync(effectiveTimeout).ConfigureAwait(false);
            } catch (TimeoutException) {
                // nobody waits for it anymore: it must not run later (if it was not sent) nor be kept
                scriptTask.Abandoned = true;
                lock (pendingScripts) {
                    runningEvaluations.Remove(scriptTask.Id);
                }
                throw new JavascriptException("Timeout", "Script evaluation timed out");
            }

            var resultJson = await scriptTask.Completion.Task.ConfigureAwait(false);
            return NativeJson.DeserializeResult<T>(resultJson);
        }

        public Task<T> EvaluateScript<T>(string script, string frameName = MainFrameName, TimeSpan? timeout = null) {
            return EvaluateScriptInternal<T>(script, null, frameName, timeout);
        }

        public void ExecuteScript(string script, string frameName = MainFrameName) {
            ThrowIfNotMainFrame(frameName);
            QueueScript(script, null, awaitResult: false);
        }

        public void ExecuteScriptFunction(string functionName, params string[] args) {
            ExecuteScriptFunctionInFrame(functionName, MainFrameName, args);
        }

        public void ExecuteScriptFunctionInFrame(string functionName, string frameName, params string[] args) {
            ThrowIfNotMainFrame(frameName);
            QueueScript(MakeScript(functionName, false, args, false), functionName, awaitResult: false);
        }

        public Task<T> EvaluateScriptFunction<T>(string functionName, params string[] args) {
            return EvaluateScriptFunctionInFrame<T>(functionName, MainFrameName, args);
        }

        public Task<T> EvaluateScriptFunctionInFrame<T>(string functionName, string frameName, params string[] args) {
            return EvaluateScriptInternal<T>(MakeScript(functionName, false, args, true), functionName, frameName, timeout: null);
        }

        protected void ExecuteScriptFunctionWithSerializedParams(string functionName, params object[] args) {
            ExecuteScriptFunctionWithSerializedParamsInFrame(functionName, MainFrameName, args);
        }

        protected void ExecuteScriptFunctionWithSerializedParamsInFrame(string functionName, string frameName, params object[] args) {
            ThrowIfNotMainFrame(frameName);
            QueueScript(MakeScript(functionName, true, args, false), functionName, awaitResult: false);
        }

        protected Task<T> EvaluateScriptFunctionWithSerializedParams<T>(string functionName, params object[] args) {
            return EvaluateScriptFunctionWithSerializedParamsInFrame<T>(functionName, MainFrameName, args);
        }

        protected Task<T> EvaluateScriptFunctionWithSerializedParamsInFrame<T>(string functionName, string frameName, params object[] args) {
            // (the unsupported frame fails the returned task, like in the other methods that return one)
            return EvaluateScriptInternal<T>(MakeScript(functionName, true, args, true), functionName, frameName, timeout: null);
        }

        // scripts run in the main frame only: a call aimed at a frame would otherwise do nothing, or return the default value, without telling
        private void ThrowIfNotMainFrame(string frameName) {
            if (!this.IsMainFrame(frameName)) {
                throw new NotSupportedException("Executing scripts in frames other than the main frame is not supported by the native web view");
            }
        }

        private static string MakeScript(string functionName, bool serializeParams, object[] args, bool emitReturn) {
            string SerializeParam(object value) {
                if (serializeParams || value == null) {
                    return JavascriptSerializer.Serialize(value);
                }
                return value.ToString();
            }
            var argsSerialized = args.Select(SerializeParam);
            return $"{(emitReturn ? "return " : string.Empty)}{functionName}({string.Join(",", argsSerialized)})";
        }

        /// <summary>
        /// Waits synchronously for the result of an evaluation.
        /// The results are delivered through the UI thread, so when called from it the application events are processed while waiting
        /// (otherwise the UI thread would block the delivery of the very result it is waiting for).
        /// Throws <see cref="ObjectDisposedException"/> when the view is disposed while waiting.
        /// </summary>
        internal T WaitForResult<T>(Task<T> task) {
            if (task.IsCompleted || !UIThread.CheckAccess()) {
                // (also a wait outside the UI thread, a method of a registered object for example, and one on a view that was already disposed)
                return ResultIfNotDisposed(task);
            }

            var timeout = DefaultScriptsExecutionTimeout ?? DefaultSynchronousWaitTimeout;
            var stopwatch = Stopwatch.StartNew();
            while (!task.IsCompleted) {
                FlushScripts();
                if (!NativeBrowserFactory.ProcessEvents(10)) {
                    throw new OperationCanceledException("The application is quitting: the result of the script is not waited for anymore");
                }
                if (isDisposing) {
                    // the events processed meanwhile disposed the view (a click that closes its tab...)
                    ThrowDisposedWhileWaiting();
                }

                if (!task.IsCompleted && stopwatch.Elapsed > timeout) {
                    throw new JavascriptException("Timeout", $"More than {timeout.TotalMilliseconds}ms elapsed waiting for a script evaluation");
                }
            }
            return ResultIfNotDisposed(task);
        }

        // The evaluations of a disposed view complete with the default value, which must not look like what the page answered.
        private T ResultIfNotDisposed<T>(Task<T> task) {
            var result = task.Result;
            if (isDisposing) {
                ThrowDisposedWhileWaiting();
            }
            return result;
        }

        private static void ThrowDisposedWhileWaiting() =>
            throw new ObjectDisposedException(nameof(WebView), "The view was disposed while waiting for the result of a script");

        // ---- javascript errors ---------------------------------------------------------------------------------------

        // The stack comes from the page (not trusted): the lines are capped and the matches have a timeout, so a crafted stack cannot hang the UI thread
        private static readonly TimeSpan StackMatchTimeout = TimeSpan.FromMilliseconds(100);
        private const int MaxStackLength = 16 * 1024;
        private const int MaxStackLineLength = 512;
        private static readonly Regex V8StackFrameRegex = new Regex(@"at\s*(?<method>.*?)\s\(?(?<location>[^\s]+):(?<line>\d+):(?<column>\d+)", RegexOptions.Compiled, StackMatchTimeout);
        private static readonly Regex JavascriptCoreStackFrameRegex = new Regex(@"^(?<method>[^@]*)@(?:(?<location>.+):(?<line>\d+):(?<column>\d+))?$", RegexOptions.Compiled, StackMatchTimeout);

        // A position the page makes up can be larger than an int: it is not worth an exception
        private static int ParsePosition(string value) {
            return int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var position) ? position : 0;
        }

        internal static JavascriptException CreateJavascriptException(string name, string message, string stack, string evaluatedFunctionName) {
            var frames = new List<JavascriptStackFrame>();

            if (!string.IsNullOrEmpty(evaluatedFunctionName)) {
                frames.Add(new JavascriptStackFrame(evaluatedFunctionName, "eval", 0, 0));
            }

            stack = stack ?? string.Empty;
            if (stack.Length > MaxStackLength) {
                stack = stack.Substring(0, MaxStackLength);
            }
            foreach (var line in stack.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
                if (line.Length > MaxStackLineLength) {
                    continue;
                }
                Match match;
                try {
                    match = V8StackFrameRegex.Match(line);
                    if (!match.Success) {
                        match = JavascriptCoreStackFrameRegex.Match(line.Trim());
                    }
                } catch (RegexMatchTimeoutException) {
                    continue;
                }
                if (match.Success) {
                    // WebKit gives no location to the frames of evaluated code (the function name is all there is)
                    var hasPosition = match.Groups["line"].Success && match.Groups["column"].Success;
                    frames.Add(new JavascriptStackFrame(match.Groups["method"].Value, match.Groups["location"].Value, hasPosition ? ParsePosition(match.Groups["column"].Value) : 0, hasPosition ? ParsePosition(match.Groups["line"].Value) : 0));
                }
            }

            return new JavascriptException(name, message, frames);
        }
    }
}
