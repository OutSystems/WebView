// Native <-> javascript bridge for the native web views (WKWebView / WebView2).
//
// Injected in every frame of every document before any page script runs (the bridge itself only runs in the top frame). It provides the contract
// that the pages of the application expect (the global is named cefglue because the pages of the application call it by that name):
//   - cefglue.checkObjectBound(name): binds a registered .NET object, available afterwards as window[name]
//   - window[name].method(...args): calls the .NET method, returns a promise with the result
// and runs scripts sent by the native side, reporting results/errors back.
// WebKit cancels a drag right after it started (dragend is raised a few ms after dragstart) when dataTransfer.setDragImage receives an image
// that has no content, e.g. "new Image()" that is used to hide the drag image. Chromium accepts it, so pages written for it (the drag and drop
// library of the design system does it on every drag) never start dragging. An empty image is replaced by a preloaded transparent pixel.
(function () {
    var dataTransfer = window.DataTransfer;
    if (!dataTransfer || !dataTransfer.prototype || !dataTransfer.prototype.setDragImage || typeof Image === "undefined") {
        return;
    }

    var originalSetDragImage = dataTransfer.prototype.setDragImage;
    var transparentPixel = new Image(); // preloaded, it has to be loaded when the drag starts
    transparentPixel.src = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    dataTransfer.prototype.setDragImage = function (image, x, y) {
        // not "instanceof HTMLImageElement": the image can come from another frame (the UI editor handles the drags of its content frame from the top
        // frame, so the image is created there), and each frame has its own HTMLImageElement
        var isImage = Object.prototype.toString.call(image) === "[object HTMLImageElement]";
        var isEmptyImage = isImage && image.naturalWidth === 0;
        return originalSetDragImage.call(this, isEmptyImage ? transparentPixel : image, x, y);
    };
})();

// A drag whose source did not set dataTransfer.effectAllowed only allows "copyMove" in WebKit (setting it at dragstart does not last: the
// drop targets see "copyMove" anyway). A drop target can ask for another effect (the design system drop targets answer "link" when the drop
// updates a link, e.g. an entity dropped on a flow): WebKit then refuses the drop, it raises dragleave and dragend instead of drop. Chromium
// accepted any effect. An effect the drag does not allow is replaced by one it allows.
(function () {
    var dataTransfer = window.DataTransfer;
    var descriptor = dataTransfer && dataTransfer.prototype && Object.getOwnPropertyDescriptor(dataTransfer.prototype, "dropEffect");
    if (!descriptor || !descriptor.set) {
        return;
    }

    Object.defineProperty(dataTransfer.prototype, "dropEffect", {
        configurable: true,
        enumerable: descriptor.enumerable,
        get: descriptor.get,
        set: function (value) {
            var allowed = this.effectAllowed;
            if (value === "link" && !/link|all|uninitialized/i.test(allowed)) {
                value = /move/i.test(allowed) ? "move" : "copy";
            }
            descriptor.set.call(this, value);
        }
    });
})();

// WebKit applies none of the rules of a stylesheet until all its @import rules have loaded or failed, Chromium applies them at once and adds the
// imported rules when they come. A theme that imports a slow or missing file is shown without any of its rules for the time of that request (the UI
// editor of ODC Studio showed its widgets with the default look until the import of a theme came back 404 from the server). The @import rules of a
// <style> are moved to <style> elements of their own, just before it: the rest of the sheet applies at once, as in Chromium.
// The cascade stays the same: the imported rules still come right before the rules of the sheet (the <style> elements of its imports are put back
// right before it when something is inserted between them or it is moved), the @layer statements that come before the imports move with them (the
// order of the layers stays the same), and the <style> elements of the imports follow the sheet: its media, title and nonce attributes and whether
// it is disabled. When the page does not let them apply (a content security policy that only allows the text of the sheet), the imports are put
// back in the sheet, which then waits for them as before. The rules are taken from the sheet WebKit parsed, so the text is not parsed here, and the
// text of the <style> is left as it is: what differs for the page is that the sheet does not list its @import rules (they are in the sheets of the
// <style> elements before it), so the indexes of its rules are shifted by them, and document.styleSheets has these sheets too.
// Only the <style> elements of the document are handled: a <link> stylesheet that imports, the <style> of a shadow root and an @import added with
// insertRule are left as they are. WebKit only (window.webkit.messageHandlers is only there in WKWebView), in every frame.
(function () {
    if (!(window.webkit && window.webkit.messageHandlers) || typeof MutationObserver === "undefined" || typeof WeakMap === "undefined") {
        return;
    }

    var splitAttribute = "data-native-split-import";
    var followedAttributes = ["media", "title"];
    // style element -> { sheet: the sheet the rules were moved out of, splits: the <style> elements that hold them, in order }
    // (WebKit parses the text again into another sheet when the style element is moved or comes back in the document, so a sheet is only split once)
    var splitImportsOf = new WeakMap();
    var stylesWithSplitImports = [];

    var isImport = function (rule) { return rule.type === 3; /* CSSRule.IMPORT_RULE */ };
    var isLayerStatement = function (rule) { return typeof CSSLayerStatementRule !== "undefined" && rule instanceof CSSLayerStatementRule; };

    var detach = function (elements) {
        elements.forEach(function (element) { if (element.parentNode) { element.parentNode.removeChild(element); } });
    };

    var forget = function (style) {
        var entry = splitImportsOf.get(style);
        if (entry) {
            splitImportsOf.delete(style);
            var index = stylesWithSplitImports.indexOf(style);
            if (index >= 0) {
                stylesWithSplitImports.splice(index, 1); // not there when its split was undone
            }
            detach(entry.splits);
        }
    };

    var followDisabled = function (style, entry) {
        var disabled = !!(entry.sheet && entry.sheet.disabled);
        entry.splits.forEach(function (split) {
            if (split.sheet && split.sheet.disabled !== disabled) {
                split.sheet.disabled = disabled;
            }
        });
    };

    var stylesheetSelector = "style, link[rel~=stylesheet i]";

    // a node that adds no stylesheet (a comment, a text, a meta) between the splits and their style element changes nothing in the cascade
    var holdsStylesheet = function (node) {
        return node.nodeType === Node.ELEMENT_NODE && (node.matches(stylesheetSelector) || !!node.querySelector(stylesheetSelector));
    };

    // the <style> elements of the rules moved out of a style element come right before it, in their order, with no other stylesheet between
    // them, and follow its state. They are moved only when they have to be: WebKit parses a moved style element again and fetches its imports again
    var attach = function (style, entry) {
        var sibling = style.previousSibling;
        var isInPlace = true;
        for (var i = entry.splits.length - 1; i >= 0 && isInPlace; i--) {
            while (sibling && sibling !== entry.splits[i] && !holdsStylesheet(sibling)) {
                sibling = sibling.previousSibling;
            }
            isInPlace = sibling === entry.splits[i];
            sibling = sibling && sibling.previousSibling;
        }
        if (!isInPlace) {
            entry.splits.forEach(function (split) { style.parentNode.insertBefore(split, style); });
        }
        followDisabled(style, entry);
    };

    var createSplit = function (style, text) {
        var split = style.ownerDocument.createElement("style");
        split.setAttribute(splitAttribute, "");
        followedAttributes.forEach(function (name) {
            if (style.hasAttribute(name)) {
                split.setAttribute(name, style.getAttribute(name));
            }
        });
        if (style.nonce) {
            split.setAttribute("nonce", style.nonce); // the attribute is hidden once the element is in the document, the property keeps it
        }
        split.textContent = text;
        return split;
    };

    var splitImports = function (style) {
        if (style.hasAttribute(splitAttribute) || !style.isConnected) {
            return;
        }
        var sheet = style.sheet;
        var entry = splitImportsOf.get(style);
        if (entry && entry.sheet === sheet) {
            return; // already split
        }
        // the text changed: the rules moved out of the previous sheet are not the ones of this one
        forget(style);

        var rules;
        try {
            rules = sheet ? sheet.cssRules : null;
        } catch (e) {
            return; // not readable
        }
        if (!rules) {
            return;
        }

        // the @import rules come before any other rule but the @layer statements (@charset is not a rule of the sheet): the rules up to the
        // last import are moved, the @layer statements among them too
        var lastImport = -1;
        for (var i = 0; i < rules.length && (isImport(rules[i]) || isLayerStatement(rules[i])); i++) {
            if (isImport(rules[i])) {
                lastImport = i;
            }
        }
        if (lastImport < 0) {
            return;
        }

        var texts = [];
        for (var j = 0; j <= lastImport; j++) {
            texts.push(rules[j].cssText);
        }
        entry = { sheet: sheet, splits: texts.map(function (text) { return createSplit(style, text); }) };
        for (var k = lastImport; k >= 0; k--) {
            sheet.deleteRule(k);
        }
        splitImportsOf.set(style, entry);
        attach(style, entry);

        if (entry.splits.some(function (split) { return !split.sheet; })) {
            // not allowed to apply (content security policy): the rules go back to the sheet, which is left as it is from now on
            detach(entry.splits);
            entry.splits = [];
            for (var m = texts.length - 1; m >= 0; m--) {
                sheet.insertRule(texts[m], 0);
            }
        } else {
            stylesWithSplitImports.push(style);
        }
    };

    var forEachStyle = function (node, action) {
        if (node.nodeName === "STYLE") {
            action(node);
        } else if (node.firstElementChild && node.getElementsByTagName) {
            Array.prototype.forEach.call(node.getElementsByTagName("style"), action);
        }
    };

    // disabling a sheet (style.disabled, style.sheet.disabled) disables the sheets of its imports too
    var followDisabledOf = function (prototype, styleOf) {
        var descriptor = prototype && Object.getOwnPropertyDescriptor(prototype, "disabled");
        if (!descriptor || !descriptor.set) {
            return;
        }
        Object.defineProperty(prototype, "disabled", {
            configurable: true,
            enumerable: descriptor.enumerable,
            get: descriptor.get,
            set: function (value) {
                descriptor.set.call(this, value);
                var style = styleOf(this);
                var entry = style && splitImportsOf.get(style);
                if (entry) {
                    followDisabled(style, entry);
                }
            }
        });
    };
    followDisabledOf(window.HTMLStyleElement && HTMLStyleElement.prototype, function (style) { return style; });
    followDisabledOf(window.StyleSheet && StyleSheet.prototype, function (sheet) { return sheet.ownerNode; }); // CSSStyleSheet inherits it

    new MutationObserver(function (mutations) {
        mutations.forEach(function (mutation) {
            var target = mutation.target;
            if (mutation.type === "attributes") {
                var entry = splitImportsOf.get(target);
                if (entry) {
                    entry.splits.forEach(function (split) {
                        if (target.hasAttribute(mutation.attributeName)) {
                            split.setAttribute(mutation.attributeName, target.getAttribute(mutation.attributeName));
                        } else {
                            split.removeAttribute(mutation.attributeName);
                        }
                    });
                }
            } else if (mutation.type === "characterData") {
                if (target.parentNode && target.parentNode.nodeName === "STYLE") {
                    splitImports(target.parentNode); // its text was changed in place
                }
            } else if (target.nodeName === "STYLE") {
                splitImports(target); // its text was added or replaced
            } else {
                Array.prototype.forEach.call(mutation.removedNodes, function (node) {
                    forEachStyle(node, function (style) {
                        if (!style.isConnected) {
                            forget(style);
                        }
                    });
                });
                Array.prototype.forEach.call(mutation.addedNodes, function (node) { forEachStyle(node, splitImports); });
            }
        });
        stylesWithSplitImports.slice().forEach(function (style) {
            if (style.isConnected) {
                attach(style, splitImportsOf.get(style));
            } else {
                forget(style);
            }
        });
    }).observe(document, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: followedAttributes });
})();

// A file dropped on a page that does not handle it replaces the page with the file. The pages of the applications handle the drops they want
// (the drop is cancelled), so what reaches the window uncancelled is dropped on nothing, apart from the file inputs, which take their files from it.
(function () {
    window.addEventListener("drop", function (e) {
        var types = e.dataTransfer && e.dataTransfer.types ? Array.prototype.slice.call(e.dataTransfer.types) : [];
        if (e.defaultPrevented || types.indexOf("Files") < 0) {
            return;
        }
        var path = e.composedPath ? e.composedPath() : [];
        var isFileInput = path.some(function (el) { return el && el.tagName === "INPUT" && el.type === "file"; });
        if (!isFileInput) {
            e.preventDefault();
        }
    }, false);
})();

// Files dragged from the file system into the page (WebView2 only): the application has to know that files are being dragged when the drag enters (the
// drop targets of the application accept or refuse the drag by it) and where they are: a page only gets the names of
// the files, and only when they are dropped. The native side is told how many files are dragged, and gets their full paths when they are dropped (before
// the page handles the drop).
(function () {
    var webview = window.chrome && window.chrome.webview;
    if (!webview || !webview.postMessageWithAdditionalObjects) {
        return;
    }

    var isDraggingFiles = false;

    function hasFiles(e) {
        var types = e.dataTransfer && e.dataTransfer.types ? Array.prototype.slice.call(e.dataTransfer.types) : [];
        return types.indexOf("Files") >= 0;
    }

    window.addEventListener("dragenter", function (e) {
        if (isDraggingFiles || !hasFiles(e)) {
            return;
        }
        isDraggingFiles = true;
        var count = 0;
        var items = e.dataTransfer.items;
        for (var i = 0; items && i < items.length; i++) {
            if (items[i].kind === "file") {
                count++;
            }
        }
        webview.postMessage(JSON.stringify({ t: "filedrag", count: Math.max(count, 1) }));
    }, true);

    window.addEventListener("dragleave", function (e) {
        if (!e.relatedTarget && (e.clientX <= 0 || e.clientY <= 0 || e.clientX >= window.innerWidth || e.clientY >= window.innerHeight)) {
            isDraggingFiles = false; // left the page
        }
    }, true);

    window.addEventListener("dragend", function () { isDraggingFiles = false; }, true);

    window.addEventListener("drop", function (e) {
        var wasDraggingFiles = isDraggingFiles;
        isDraggingFiles = false;
        var files = e.dataTransfer && e.dataTransfer.files ? Array.prototype.slice.call(e.dataTransfer.files) : [];
        if (wasDraggingFiles && files.length > 0) {
            webview.postMessageWithAdditionalObjects(JSON.stringify({ t: "filedrop" }), files);
        }
    }, true);
})();

// Drag and drop diagnostics: they only exist while tracing (WEBVIEW_NATIVE_TRACE=1), nothing is registered otherwise (the keys and the data that
// are dropped are logged). Runs in every frame (the bridge below only runs in the top frame): pages that show their views in iframes need it in every frame.
(function () {
    if (!window.__rvTrace) {
        return;
    }

    function log(text) {
        // only while tracing (WEBVIEW_NATIVE_TRACE=1): it logs the keys and the data that are dropped on the page
        if (!window.__rvTrace) {
            return;
        }
        // visible in the web inspector console of the frame, and in the native trace (stderr)
        console.log(text);
        try {
            var handler = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.rvBridge;
            if (handler) {
                handler.postMessage(JSON.stringify({ t: "console", level: "log", text: text }));
            }
        } catch (e) {
            // ignore
        }
    }
    var where = function () {
        var isTop = false;
        try { isTop = window.top === window; } catch (e) { /* cross origin */ }
        return (isTop ? "top" : "iframe") + " " + location.href.substring(0, 80);
    };
    // drag/dragover fire continuously: only log the first few of each drag (the counters restart on every dragstart)
    var counts = { drag: 0, dragover: 0 };
    ["mousedown", "dragstart", "drag", "dragenter", "dragover", "dragleave", "drop", "dragend", "mouseup"].forEach(function (name) {
        document.addEventListener(name, function (e) {
            if (name === "dragstart") {
                counts.drag = 0;
                counts.dragover = 0;
            }
            if ((name === "drag" || name === "dragover") && ++counts[name] > 3) {
                return;
            }
            var dt = e.dataTransfer;
            // the view frames render their views inside open shadow roots: the event target is retargeted to the host,
            // the composed path has the real element and its ancestors (across the shadow boundaries)
            var path = e.composedPath ? e.composedPath() : [];
            var describe = function (el) { return el && el.tagName ? el.tagName + "." + (el.getAttribute && el.getAttribute("class") || "") : String(el); };
            var draggables = path.filter(function (el) { return el.draggable === true; }).map(describe);
            log("[DND] " + name + " t=" + Math.round(performance.now()) +
                " target=" + describe(e.target) +
                " realTarget=" + describe(path[0]) +
                " draggablesInPath=" + JSON.stringify(draggables) +
                " defaultPrevented=" + e.defaultPrevented +
                " types=" + (dt ? JSON.stringify(Array.prototype.slice.call(dt.types)) + " effectAllowed=" + dt.effectAllowed + " dropEffect=" + dt.dropEffect : "n/a") +
                " xy=" + e.clientX + "," + e.clientY + " frame=[" + where() + "]");
            if (name === "drop" && dt) {
                // the data is only readable during the drop; an empty value for a listed type means it is not shared with this document
                Array.prototype.forEach.call(dt.types, function (type) {
                    var value;
                    try { value = dt.getData(type); } catch (err) { value = "<error " + err + ">"; }
                    log("[DND] drop data type=" + type + " length=" + (value ? value.length : 0) + " value=" + (value || "").substring(0, 60));
                });
            }
        }, true);
    });
    // the outcome of the page handlers, read once the event finished dispatching: a drop is only delivered when dragenter/dragover were cancelled
    // and the drop effect is not "none". Logged when the outcome, or the element under the pointer, changes (restarts on every dragstart)
    var lastOutcome = {};
    document.addEventListener("dragstart", function () { lastOutcome = {}; }, true);
    ["dragenter", "dragover"].forEach(function (name) {
        document.addEventListener(name, function (e) {
            var path = e.composedPath ? e.composedPath() : [];
            var element = path[0] && path[0].tagName ? path[0].tagName + "." + (path[0].getAttribute("class") || "") : "?";
            setTimeout(function () {
                var dt = e.dataTransfer;
                var key = e.defaultPrevented + "/" + (dt && dt.dropEffect) + "/" + element;
                if (lastOutcome[name] === key) {
                    return;
                }
                lastOutcome[name] = key;
                log("[DND] outcome " + name + " cancelled=" + e.defaultPrevented + " dropEffect=" + (dt && dt.dropEffect) + " effectAllowed=" + (dt && dt.effectAllowed) +
                    " realTarget=" + element + " xy=" + e.clientX + "," + e.clientY);
            }, 0);
        }, true);
    });
    // after the page handlers ran (bubble phase on window): was the event accepted as a drop target? (a drop only happens when dragenter/dragover were cancelled
    // and the dropEffect is allowed by the effectAllowed of the source)
    // keyboard: does the page receive the keys (shortcuts are raised from keydown handlers of the views), and where is the focus?
    ["keydown", "keyup", "copy", "cut", "paste"].forEach(function (name) {
        document.addEventListener(name, function (e) {
            var active = document.activeElement;
            while (active && active.shadowRoot && active.shadowRoot.activeElement) {
                active = active.shadowRoot.activeElement;
            }
            var path = e.composedPath ? e.composedPath() : [];
            log("[KEY] " + name + " key=" + e.key + " keyCode=" + e.keyCode + " ctrl=" + e.ctrlKey + " alt=" + e.altKey + " shift=" + e.shiftKey + " meta=" + e.metaKey +
                " realTarget=" + (path[0] && path[0].tagName ? path[0].tagName + "." + (path[0].getAttribute("class") || "") : "?") +
                " active=" + (active && active.tagName ? active.tagName + "." + (active.getAttribute("class") || "") : "none") +
                " hasFocus=" + document.hasFocus() + " defaultPrevented(before handlers)=" + e.defaultPrevented);
        }, true);
        window.addEventListener(name, function (e) {
            if (name === "keydown") {
                log("[KEY] after-handlers keydown key=" + e.key + " defaultPrevented=" + e.defaultPrevented);
            }
        }, false);
    });

    // the drop effect is updated from the answer of the .net side, so a dragover is logged when its outcome changes
    var lastWindowOutcome = "";
    ["dragenter", "dragover", "drop", "dragleave"].forEach(function (name) {
        window.addEventListener(name, function (e) {
            var outcome = e.defaultPrevented + "/" + (e.dataTransfer && e.dataTransfer.dropEffect) + "/" + (e.dataTransfer && e.dataTransfer.effectAllowed);
            if (name === "dragover" && outcome === lastWindowOutcome) {
                return;
            }
            lastWindowOutcome = outcome;
            var path = e.composedPath ? e.composedPath() : [];
            log("[DND] after-handlers " + name + " defaultPrevented=" + e.defaultPrevented + " dropEffect=" + (e.dataTransfer && e.dataTransfer.dropEffect) +
                " effectAllowed=" + (e.dataTransfer && e.dataTransfer.effectAllowed) + " realTarget=" + (path[0] && path[0].tagName ? path[0].tagName + "." + (path[0].getAttribute("class") || "") : "?"));
        }, false);
    });
    log("[DND] document ready frame=[" + where() + "] origin=" + window.origin);
})();

// The input settings (keyboard, context menu, file dialogs) are applied in every frame: the pages are shown in frames and the
// events of a frame never reach the listeners of its parent. The top frame receives the settings from the native side (through
// the bridge below) and hands them down with postMessage; a frame asks its parent for them when it starts. A frame only accepts
// the settings from its parent.
(function () {
    "use strict";

    if (window.__rvFrameFlags) {
        return;
    }

    var MESSAGE = "__rvFrameFlags";
    var ASK = "__rvFrameFlagsAsk";
    var COMMAND = "__rvEditCommand";
    var ERROR = "__rvFrameError";
    var flags = { keyboard: false, contextMenu: false, fileDialogs: false };

    function forward() {
        var frames = window.frames;
        for (var i = 0; i < frames.length; i++) {
            try {
                frames[i].postMessage({ t: MESSAGE, flags: flags }, "*");
            } catch (e) {
                // ignore
            }
        }
    }

    function set(values) {
        for (var key in flags) {
            if (values && Object.prototype.hasOwnProperty.call(values, key)) {
                flags[key] = !!values[key];
            }
        }
        forward();
    }

    // Runs an editing command (undo, redo, delete...) in the frame that has the focus: a script of the native side only runs in the main
    // frame, and document.execCommand acts on the selection of the document it is called on, not on one inside a child frame.
    function execCommand(name) {
        var active = document.activeElement;
        if (active && active.tagName === "IFRAME" && active.contentWindow) {
            try {
                active.contentWindow.postMessage({ t: COMMAND, name: name }, "*");
                return;
            } catch (e) {
                // fall through to this document
            }
        }
        try {
            document.execCommand(name);
        } catch (e) {
            // ignore
        }
    }

    window.__rvFrameFlags = { set: set, execCommand: execCommand };

    var isTop = true;
    try {
        isTop = window.top === window;
    } catch (e) {
        isTop = false;
    }

    window.addEventListener("message", function (e) {
        var data = e.data;
        if (!data || typeof data !== "object") {
            return;
        }
        if (data.t === MESSAGE) {
            if (!isTop && e.source === window.parent) {
                set(data.flags);
            }
        } else if (data.t === COMMAND) {
            if (!isTop && e.source === window.parent && typeof data.name === "string") {
                execCommand(data.name);
            }
        } else if (data.t === ASK && e.source && e.source !== window) {
            try {
                e.source.postMessage({ t: MESSAGE, flags: flags }, "*");
            } catch (err) {
                // ignore
            }
        }
    });

    if (!isTop) {
        try {
            window.parent.postMessage({ t: ASK }, "*");
        } catch (e) {
            // ignore
        }

        // The uncaught errors of a frame are handed to the top frame (the bridge only runs there), with the name of the frame.
        // Same notice as the one that the top frame ignores (see the uncaught errors below).
        var frameBenignError = /^ResizeObserver loop (limit exceeded|completed with undelivered notifications)/;
        window.addEventListener("error", function (e) {
            var error = e.error;
            if (!error && frameBenignError.test(e.message || "")) {
                return;
            }
            try {
                window.top.postMessage({
                    t: ERROR,
                    frame: String(window.name || ""),
                    message: String((error && error.message) || e.message || "Uncaught error"),
                    name: String((error && error.name) || "Error"),
                    stack: String((error && error.stack) || "")
                }, "*");
            } catch (err) {
                // ignore
            }
        });
    }

    ["keydown", "keypress", "keyup"].forEach(function (type) {
        window.addEventListener(type, function (e) {
            if (flags.keyboard) {
                e.preventDefault();
                e.stopImmediatePropagation();
            }
        }, true);
    });

    window.addEventListener("contextmenu", function (e) {
        if (flags.contextMenu) {
            e.preventDefault();
        }
    }, true);

    // WebView2 has no event for the file chooser: the click that opens it is cancelled instead (a label forwards its click to the
    // input). The target is taken from the composed path, a click inside a shadow root is retargeted to its host.
    window.addEventListener("click", function (e) {
        if (!flags.fileDialogs) {
            return;
        }
        var path = typeof e.composedPath === "function" ? e.composedPath() : [];
        var target = path.length > 0 ? path[0] : e.target;
        if (target && target.tagName === "INPUT" && target.type === "file") {
            e.preventDefault();
            e.stopImmediatePropagation();
        }
    }, true);

    // the choosers that are opened without a click on the input
    var inputPrototype = window.HTMLInputElement && window.HTMLInputElement.prototype;
    if (inputPrototype && typeof inputPrototype.showPicker === "function") {
        var originalShowPicker = inputPrototype.showPicker;
        inputPrototype.showPicker = function () {
            if (flags.fileDialogs && this.type === "file") {
                return;
            }
            return originalShowPicker.apply(this, arguments);
        };
    }
    ["showOpenFilePicker", "showSaveFilePicker", "showDirectoryPicker"].forEach(function (name) {
        var original = window[name];
        if (typeof original === "function") {
            window[name] = function () {
                if (flags.fileDialogs) {
                    return Promise.reject(new DOMException("File dialogs are disabled", "AbortError"));
                }
                return original.apply(this, arguments);
            };
        }
    });
})();

(function () {
    "use strict";

    // only the top frame is bridged (WebView2 runs the script in every frame)
    try {
        if (window.top !== window) {
            return;
        }
    } catch (e) {
        return;
    }

    if (window.__rv) {
        return;
    }

    var pendingCalls = new Map();
    var pendingBinds = new Map();
    var nextCallId = 1;
    var traceEnabled = false;
    var developerKeysEnabled = false;

    function postRaw(text) {
        var handler = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.rvBridge;
        if (handler) {
            handler.postMessage(text); // WKWebView
        } else if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage(text); // WebView2
        }
    }

    function post(message) {
        postRaw(JSON.stringify(message));
    }

    function toBase64(bytes) {
        var chunk = 0x8000;
        var text = "";
        for (var i = 0; i < bytes.length; i += chunk) {
            text += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
        }
        return btoa(text);
    }

    // typed arrays are sent as base64 strings (binary .net parameters/results are base64 encoded too)
    function replacer(key, value) {
        if (value instanceof Uint8Array) {
            return toBase64(value);
        }
        if (value === undefined) {
            return null;
        }
        return value;
    }

    function serialize(value) {
        // JSON.stringify gives undefined (not a string) for a function or a symbol: that is sent as null, a result must always be a string
        var json = value === undefined ? undefined : JSON.stringify(value, replacer);
        return json === undefined ? "null" : json;
    }

    function describeError(error) {
        if (error && typeof error === "object") {
            return {
                name: String(error.name || "Error"),
                message: String(error.message === undefined ? error : error.message),
                stack: String(error.stack || "")
            };
        }
        return { name: "Error", message: String(error), stack: "" };
    }

    function callNative(objectName, methodName, args) {
        return new Promise(function (resolve, reject) {
            var id = nextCallId++;
            var argsJson;
            try {
                argsJson = serialize(Array.prototype.slice.call(args));
            } catch (e) {
                reject(e);
                return;
            }
            pendingCalls.set(id, { resolve: resolve, reject: reject });
            post({ t: "call", id: id, obj: objectName, method: methodName, args: argsJson });
        });
    }

    var bridge = {

        // ---- native -> js ----------------------------------------------------------------------------------------

        // defines window[name], exposing the specified methods as functions that call the .net object
        defineObject: function (name, methods) {
            if (Object.prototype.hasOwnProperty.call(window, name)) {
                return;
            }
            var proxy = {};
            methods.forEach(function (methodName) {
                proxy[methodName] = function () {
                    return callNative(name, methodName, arguments);
                };
            });
            Object.defineProperty(window, name, { value: Object.freeze(proxy), configurable: true, enumerable: false, writable: false });
        },

        undefineObject: function (name) {
            delete window[name];
        },

        bound: function (name, success, error) {
            var waiters = pendingBinds.get(name);
            pendingBinds.delete(name);
            if (waiters) {
                waiters.forEach(function (waiter) {
                    if (success) {
                        waiter.resolve(true);
                    } else {
                        waiter.reject(new Error(error || ("Object named " + name + " was not found. Make sure it was registered before.")));
                    }
                });
            }
        },

        // the page was restored from the back/forward cache: what it had in flight was answered to a document that native dropped, so the calls
        // are rejected (the page can ask again) and the objects the page still waits for are asked for again
        restored: function () {
            var calls = Array.from(pendingCalls.values());
            pendingCalls.clear();
            calls.forEach(function (call) {
                call.reject(new Error("The page was restored from the cache while the call was running"));
            });
        },

        rebind: function () {
            pendingBinds.forEach(function (waiters, name) {
                post({ t: "bind", name: name });
            });
        },

        resolve: function (id, value) {
            var call = pendingCalls.get(id);
            if (call) {
                pendingCalls.delete(id);
                call.resolve(value);
            }
        },

        reject: function (id, message) {
            var call = pendingCalls.get(id);
            if (call) {
                pendingCalls.delete(id);
                call.reject(new Error(message));
            }
        },

        // ---- results of the scripts executed by the native side -------------------------------------------------

        // id 0 is used for scripts whose result is not awaited (errors are reported as unhandled exceptions)
        reply: function (id, value) {
            var json;
            try {
                json = serialize(value);
            } catch (e) {
                bridge.fail(id, e);
                return;
            }
            post({ t: "res", id: id, ok: true, v: json });
        },

        // fn: name of the function being executed (the arguments are not reported, they can contain sensitive information)
        // compiling: the script could not be compiled, it did not run (native sends it again when the page refused eval)
        fail: function (id, error, fn, compiling) {
            post({ t: "res", id: id, ok: false, v: describeError(error), fn: fn || "", c: !!compiling });
        },

        // ---- configuration ---------------------------------------------------------------------------------------

        // the input settings are applied in every frame (see window.__rvFrameFlags at the top of this file)
        setKeyboardDisabled: function (disabled) {
            window.__rvFrameFlags.set({ keyboard: disabled });
        },

        setContextMenuDisabled: function (disabled) {
            window.__rvFrameFlags.set({ contextMenu: disabled });
        },

        setFileDialogsDisabled: function (disabled) {
            window.__rvFrameFlags.set({ fileDialogs: disabled });
        },

        setTrace: function (enabled) {
            traceEnabled = !!enabled;
        },

        // the native view receives the key events directly, so F12 (toggle developer tools) is detected here
        setDeveloperKeysEnabled: function (enabled) {
            developerKeysEnabled = !!enabled;
        }
    };

    // same contract used by the loader to wait for a native object to be available
    window.cefglue = {
        checkObjectBound: function (name) {
            if (Object.prototype.hasOwnProperty.call(window, name)) {
                return Promise.resolve(true);
            }
            return new Promise(function (resolve, reject) {
                var waiters = pendingBinds.get(name);
                if (!waiters) {
                    waiters = [];
                    pendingBinds.set(name, waiters);
                    post({ t: "bind", name: name });
                }
                waiters.push({ resolve: resolve, reject: reject });
            });
        },

        deleteObjectBound: function (name) {
            delete window[name];
        }
    };

    Object.defineProperty(window, "__rv", { value: Object.freeze(bridge), configurable: false, enumerable: false, writable: false });

    // ---- uncaught errors ---------------------------------------------------------------------------------------

    // Browsers dispatch this as an error event, but it is only a notice (the observer could not deliver every notification in the same frame,
    // it will in the next one) and it is not an exception. It repeats on every frame while it lasts.
    var benignErrorMessage = /^ResizeObserver loop (limit exceeded|completed with undelivered notifications)/;

    window.addEventListener("error", function (e) {
        // only runtime errors reach the window (resource load errors do not bubble)
        var error = e.error;
        if (!error && benignErrorMessage.test(e.message || "")) {
            return;
        }
        post({
            t: "jserr",
            message: (error && error.message) || e.message || "Uncaught error",
            name: (error && error.name) || "Error",
            stack: (error && error.stack) || "",
            url: e.filename || "",
            line: e.lineno || 0,
            col: e.colno || 0
        });
    });

    // The uncaught errors of the frames (sent by the first block of this file) are reported like the ones of the top frame, with the frame name.
    // The page is not trusted: only the shape is checked here, and the native side limits what it takes.
    window.addEventListener("message", function (e) {
        var data = e.data;
        if (!data || typeof data !== "object" || data.t !== "__rvFrameError" || !e.source || e.source === window) {
            return;
        }
        try {
            if (e.source.top !== window) {
                return; // not a frame of this page
            }
        } catch (err) {
            return;
        }
        if (typeof data.message !== "string" || typeof data.name !== "string" || typeof data.stack !== "string" || typeof data.frame !== "string") {
            return;
        }
        post({ t: "jserr", frame: data.frame, message: data.message, name: data.name, stack: data.stack });
    });

    // ---- input ---------------------------------------------------------------------------------------------------

    window.addEventListener("keydown", function (e) {
        if (developerKeysEnabled && e.key === "F12") {
            post({ t: "f12" });
        }
    }, true);

    // ---- diagnostics (only forwarded to native when tracing is enabled) ------------------------------------------

    ["log", "warn", "error"].forEach(function (level) {
        var original = console[level];
        console[level] = function () {
            if (traceEnabled) {
                try {
                    post({ t: "console", level: level, text: Array.prototype.map.call(arguments, String).join(" ") });
                } catch (e) { /* ignore */ }
            }
            return original.apply(console, arguments);
        };
    });

    // failed requests are only reported in the console as "Load failed", without the url: trace them
    var originalFetch = window.fetch;
    if (originalFetch) {
        window.fetch = function (input) {
            var result = originalFetch.apply(this, arguments);
            result.catch(function (e) {
                if (traceEnabled) {
                    post({ t: "console", level: "error", text: "fetch failed: " + ((input && input.url) || input) + " (" + e + ")" });
                }
            });
            return result;
        };
    }
    var originalOpen = XMLHttpRequest.prototype.open;
    XMLHttpRequest.prototype.open = function (method, url) {
        this.addEventListener("error", function () {
            if (traceEnabled) {
                post({ t: "console", level: "error", text: "xhr failed: " + method + " " + url });
            }
        });
        return originalOpen.apply(this, arguments);
    };

    // the javascript context of the document is ready, native can start flushing scripts. A page whose content security policy
    // forbids eval cannot run the scripts that native compiles with it (see CompileScript): native is told, it sends them as they are.
    var evalAllowed = true;
    try {
        (0, eval)("0");
    } catch (e) {
        evalAllowed = false;
    }
    post({ t: "ctx", eval: evalAllowed });
    // A page restored from the back/forward cache is not created again, so this script does not run again: native released the context when the
    // navigation committed, and is told that the document of the page is ready once more.
    window.addEventListener("pageshow", function (event) {
        if (event.persisted) {
            window.__rv.restored();
            post({ t: "ctx", eval: evalAllowed });
            window.__rv.rebind();
        }
    });

    // A policy in a <meta> tag is only in force once the parser reaches it, after this script ran: the page said that eval is allowed, and
    // the scripts of native that were compiled with it are refused. Native is told, it sends them as they are (and the refused ones again).
    document.addEventListener("securitypolicyviolation", function (event) {
        if (evalAllowed && event.blockedURI === "eval") {
            evalAllowed = false;
            post({ t: "evalblocked" });
        }
    }, true);
})();
