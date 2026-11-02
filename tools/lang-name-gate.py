#!/usr/bin/env python3
"""Language names in the shared compiler (docs/ARCHITECTURE-BOUNDARY.md, "Plan for the separation").

    tools/lang-name-gate.py            print the table, compare with the baseline; exit 1 if the gate fails
    tools/lang-name-gate.py --update   rewrite the baseline to the current counts (only when counts went down)
    tools/lang-name-gate.py --lines F  print each hit of file F with its bucket

The gate fails when
  * a file under compiler/IR or compiler/CodeGen names a language pack or a language's own assembly, or
  * the count of F# or JS names in a file there is above its baseline (a new file has baseline 0), or
  * --update would raise a count.

What counts. A file is tokenized with comments removed. A token is a language name when it spells the language:
  F#: contains "fsharp" in any case.
  JS: "JavaScript", "Js" before a capital or at a word end ("LetJsNewArray", "EJsPrim"), "js_" / "_js_" in a snake
      name, "jsFoo", or a JS_ environment flag. The dotted namespace of this repository ("Js.IR.Types") is not a name.
Buckets, so that real coupling can be told from naming:
  env      a JS_ environment flag (a name only)
  builtin  a runtime builtin named in a string ("js_add_slow", "fsharp_array_new:...")
  node     an IR union case, as a constructor or a pattern
  ident    any other identifier (a helper, a type, a field)
comment hits are reported but are not counted by the gate.
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
SCOPES = ["compiler/IR", "compiler/CodeGen"]
BASELINE = ROOT / "tools" / "lang-names.baseline"
IR_TYPE_FILES = [
    "compiler/IR/Types.fs", "compiler/IR/HighLang.fs", "compiler/IR/Core.fs", "compiler/IR/CfgIR.fs",
    "compiler/IR/CpsConvert.fs", "compiler/IR/Linearity.fs", "compiler/IR/LowIR.fs",
]
# A shared file may not mention these: they are packs, or assemblies that sit above the backend.
PACK_REFERENCES = re.compile(
    r"\bJs\.(FSharpBackend|JavaScriptBackend|FSharpRuntime|Runtime|Compile|Lang)\b|\bFSharpBuiltinFacts\b|\bFSharpPack\b")

FSHARP = re.compile(r"fsharp", re.I)
JS = re.compile(r"JavaScript|javaScript|javascript|Js(?=[A-Z_]|$)|(?<![A-Za-z])js(?=[A-Z_]|$)|_js_|^JS_|^js$")


def strip(text):
    """Split source into (code, comments, strings). Lines are kept so a hit can be located."""
    code, comments, strings = [], [], []
    i, n, line, depth = 0, len(text), 1, 0
    while i < n:
        c = text[i]
        if depth:
            if text.startswith("*)", i):
                depth -= 1
                i += 2
            elif text.startswith("(*", i):
                depth += 1
                i += 2
            else:
                comments.append((line, c))
                line += c == "\n"
                i += 1
        elif text.startswith("//", i):
            j = text.find("\n", i)
            j = n if j < 0 else j
            comments.append((line, text[i:j]))
            i = j
        elif text.startswith("(*", i) and not text.startswith("(*)", i):
            depth = 1
            i += 2
        elif c == '"':
            triple = text.startswith('"""', i)
            q = '"""' if triple else '"'
            j = i + len(q)
            buf = []
            while j < n and not text.startswith(q, j):
                if not triple and text[j] == "\\":
                    buf.append(text[j:j + 2])
                    j += 2
                else:
                    buf.append(text[j])
                    j += 1
            body = "".join(buf)
            strings.append((line, body))
            code.append('""')
            line += body.count("\n")
            i = j + len(q)
        elif c == "'" and i + 2 < n and (text[i + 2] == "'" or (text[i + 1] == "\\" and text.find("'", i + 2) - i <= 8)):
            i = text.find("'", i + 2) + 1 if text[i + 1] == "\\" else i + 3
        else:
            code.append(c)
            line += c == "\n"
            i += 1
    return "".join(code), comments, strings


TOKEN = re.compile(r"[A-Za-z_][A-Za-z0-9_']*(?:\.[A-Za-z_][A-Za-z0-9_']*)*")


def union_cases():
    cases = set()
    for rel in IR_TYPE_FILES:
        path = ROOT / rel
        if path.exists():
            code = strip(path.read_text())[0]
            cases.update(re.findall(r"^\s*\|\s*([A-Z][A-Za-z0-9_]*)\s*(?:of\b|$|//|\|)", code, re.M))
    return cases


def language_of(token):
    if FSHARP.search(token):
        return "fsharp"
    if JS.search(token):
        return "js"
    return None


def scan(path, cases):
    """Yields (line, language, bucket, token)."""
    text = path.read_text()
    code, comments, strings = strip(text)
    # Tokens of the code, located by counting newlines.
    line = 1
    pos = 0
    for m in TOKEN.finditer(code):
        line += code.count("\n", pos, m.start())
        pos = m.start()
        for part in dotted_parts(m.group(0)):
            lang = language_of(part)
            if lang:
                yield line, lang, "node" if part in cases else "ident", part
    for line, s in strings:
        for m in re.finditer(r"[A-Za-z_][A-Za-z0-9_]*", s):
            t = m.group(0)
            lang = language_of(t)
            if lang:
                yield line, lang, "env" if t.startswith("JS_") else "builtin", t
    for line, c in comments:
        for m in re.finditer(r"[A-Za-z_#][A-Za-z0-9_#]*", c):
            t = m.group(0)
            if t in ("F#",) or language_of(t):
                yield line, "fsharp" if t == "F#" or FSHARP.search(t) else "js", "comment", t


def dotted_parts(token):
    parts = token.split(".")
    if parts[0] == "Js":  # the repository's namespace: Js.IR.Types, Js.QuoteLang.TypedPtr...
        parts = parts[2:]
    return parts


def files():
    for scope in SCOPES:
        yield from sorted((ROOT / scope).glob("*.fs"))


def collect():
    cases = union_cases()
    table = {}
    for path in files():
        rel = str(path.relative_to(ROOT))
        row = {}
        for _, lang, bucket, _ in scan(path, cases):
            row[(lang, bucket)] = row.get((lang, bucket), 0) + 1
        table[rel] = row
    return table


def total(row, lang):
    return sum(v for (l, b), v in row.items() if l == lang and b != "comment")


def read_baseline():
    base = {}
    if BASELINE.exists():
        for ln in BASELINE.read_text().splitlines():
            if ln and not ln.startswith("#"):
                rel, fs, js = ln.split()
                base[rel] = (int(fs), int(js))
    return base


def pack_reference_errors():
    errors = []
    for path in files():
        code = strip(path.read_text())[0]
        for i, ln in enumerate(code.split("\n"), 1):
            m = PACK_REFERENCES.search(ln)
            if m:
                errors.append("%s:%d references %s" % (path.relative_to(ROOT), i, m.group(0)))
    return errors


def main():
    args = sys.argv[1:]
    if args[:1] == ["--lines"]:
        cases = union_cases()
        for line, lang, bucket, tok in sorted(scan(ROOT / args[1], cases)):
            print("%6d %-6s %-8s %s" % (line, lang, bucket, tok))
        return 0
    table = collect()
    base = read_baseline()
    head = "%-34s %7s %6s %7s %6s %6s %6s %7s %6s %7s %6s %6s" % (
        "file", "F#", "base", "JS", "base", "node", "ident", "builtin", "env", "F#node", "F#id", "cmnt")
    print(head)
    failures = pack_reference_errors()
    totals = [0, 0, 0, 0]
    for rel, row in table.items():
        fs, js = total(row, "fsharp"), total(row, "js")
        bfs, bjs = base.get(rel, (0, 0))
        get = lambda l, b: row.get((l, b), 0)
        print("%-34s %7d %6d %7d %6d %6d %6d %7d %6d %7d %6d %6d" % (
            rel.replace("compiler/", ""), fs, bfs, js, bjs, get("js", "node"), get("js", "ident"), get("js", "builtin"),
            get("js", "env"), get("fsharp", "node"), get("fsharp", "ident") + get("fsharp", "builtin"),
            get("js", "comment") + get("fsharp", "comment")))
        totals = [totals[0] + fs, totals[1] + bfs, totals[2] + js, totals[3] + bjs]
        if fs > bfs:
            failures.append("%s: F# names rose from %d to %d" % (rel, bfs, fs))
        if js > bjs:
            failures.append("%s: JS names rose from %d to %d" % (rel, bjs, js))
    print("%-34s %7d %6d %7d %6d" % ("TOTAL", *totals))
    if args[:1] == ["--update"]:
        if base:
            rising = [f for f in failures if "rose" in f]
            if rising:
                print("refusing to raise the baseline:\n  " + "\n  ".join(rising), file=sys.stderr)
                return 1
        body = "# file  fsharp-names  js-names (tools/lang-name-gate.py). This file only ever goes down.\n"
        for rel, row in table.items():
            body += "%s %d %d\n" % (rel, total(row, "fsharp"), total(row, "js"))
        BASELINE.write_text(body)
        print("baseline updated")
        return 0
    if failures:
        print("LANG-NAME GATE FAILED:\n  " + "\n  ".join(failures), file=sys.stderr)
        return 1
    print("lang-name gate: ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())
