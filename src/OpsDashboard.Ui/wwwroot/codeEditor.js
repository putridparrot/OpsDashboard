// A light code editor: a transparent <textarea> over a highlighted <pre>, with a line-number gutter.
// Blazor owns the value; this module only paints highlighting, numbers lines and handles Tab.

const KQL_KEYWORDS = new Set([
    "where", "project", "project-away", "project-rename", "project-reorder", "extend", "summarize", "by", "order", "sort",
    "asc", "desc", "top", "take", "limit", "count", "distinct", "join", "kind", "on", "union", "let", "mv-expand",
    "mv-apply", "parse", "evaluate", "render", "search", "find", "in", "has", "has_any", "has_all", "contains",
    "startswith", "endswith", "matches", "regex", "between", "and", "or", "not", "inner", "leftouter", "rightouter",
    "fullouter", "leftanti", "rightanti", "leftsemi", "rightsemi", "innerunique", "isfuzzy", "with", "as", "datatable",
    "range", "step", "from", "to", "invoke", "materialize", "toscalar", "print", "make-series", "lookup", "sample",
    "sample-distinct", "serialize", "facet", "fork", "getschema", "true", "false", "null", "contains_cs", "has_cs",
    "notcontains", "notempty", "isempty", "isnotempty", "isnull", "isnotnull", "ago", "now", "bin",
]);

const TOKEN = /(\/\/[^\n]*)|(@?"(?:[^"\\\n]|\\.)*"?|@?'(?:[^'\\\n]|\\.)*'?)|(\b\d+(?:\.\d+)?(?:[a-z]+)?\b)|([A-Za-z_][\w-]*(?=\s*\())|([A-Za-z_][\w-]*)|(\|)|(=~|!~|==|!=|<=|>=|!in~?|in~|[=<>+\-*\/%])/g;

function escape(text) {
    return text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}

function highlightKql(text) {
    let html = "";
    let last = 0;
    for (const m of text.matchAll(TOKEN)) {
        html += escape(text.slice(last, m.index));
        const [token, comment, string, number, fn, word, pipe, op] = m;
        let cls = null;
        if (comment) cls = "com";
        else if (string) cls = "str";
        else if (number) cls = "num";
        else if (fn) cls = KQL_KEYWORDS.has(fn.toLowerCase()) ? "kw" : "fn";
        else if (word) cls = KQL_KEYWORDS.has(word.toLowerCase()) ? "kw" : null;
        else if (pipe) cls = "pipe";
        else if (op) cls = "op";
        html += cls ? `<span class="od-k-${cls}">${escape(token)}</span>` : escape(token);
        last = m.index + token.length;
    }
    return html + escape(text.slice(last));
}

function paint(root) {
    const input = root.querySelector("textarea");
    const code = root.querySelector(".od-code-highlight code");
    const gutter = root.querySelector(".od-code-gutter");
    const text = input.value;
    // A trailing newline needs a character after it, or the <pre> is a line shorter than the textarea.
    code.innerHTML = (root.dataset.language === "kql" ? highlightKql(text) : escape(text)) + "\n ";
    const lines = text.split("\n").length;
    if (gutter.childElementCount !== lines) {
        gutter.textContent = Array.from({ length: lines }, (_, i) => i + 1).join("\n");
    }
    sync(root);
}

function sync(root) {
    const input = root.querySelector("textarea");
    root.querySelector(".od-code-highlight").scrollTop = input.scrollTop;
    root.querySelector(".od-code-highlight").scrollLeft = input.scrollLeft;
    root.querySelector(".od-code-gutter").scrollTop = input.scrollTop;
}

function keydown(root, e) {
    const input = e.target;
    if (e.key === "Tab" && !e.ctrlKey && !e.altKey) {
        e.preventDefault();
        const start = input.selectionStart, end = input.selectionEnd;
        if (e.shiftKey) {
            // Outdent the current line.
            const lineStart = input.value.lastIndexOf("\n", start - 1) + 1;
            const spaces = input.value.slice(lineStart, lineStart + 4).match(/^ */)[0].length;
            if (spaces > 0) {
                input.setRangeText("", lineStart, lineStart + spaces, "preserve");
                input.selectionStart = input.selectionEnd = Math.max(lineStart, start - spaces);
            }
        } else {
            input.setRangeText("    ", start, end, "end");
        }
        input.dispatchEvent(new Event("input", { bubbles: true }));
    } else if (e.key === "Enter" && !e.ctrlKey && !e.shiftKey) {
        // Keep the current line's indentation.
        e.preventDefault();
        const start = input.selectionStart;
        const lineStart = input.value.lastIndexOf("\n", start - 1) + 1;
        const indent = input.value.slice(lineStart, start).match(/^\s*/)[0];
        input.setRangeText("\n" + indent, start, input.selectionEnd, "end");
        input.dispatchEvent(new Event("input", { bubbles: true }));
    }
}

export function attach(root) {
    const input = root.querySelector("textarea");
    input.addEventListener("input", () => paint(root));
    input.addEventListener("scroll", () => sync(root));
    input.addEventListener("keydown", e => keydown(root, e));
    paint(root);
}

/** Called after Blazor changes the value itself (e.g. another query was opened). */
export function refresh(root) {
    paint(root);
}
