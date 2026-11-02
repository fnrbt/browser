#!/usr/bin/env python3
"""An HTML-spec-sized synthetic page: the single-page HTML Standard has about 14 MB of
markup, and that is the target here (argument 1, default 5000 subsections, is the
number of subsections; argument 2 the output file). Flat, deep in sections, many inline
elements, tables and code; one style sheet. Deterministic: no randomness."""
import sys
n = int(sys.argv[1]) if len(sys.argv) > 1 else 5000
out = open(sys.argv[2] if len(sys.argv) > 2 else "/dev/stdout", "w")
words = ("element attribute algorithm parser document fragment token insertion mode stack "
         "open elements conforming user agent must run following steps return node").split()
def sentence(i, k):
    return " ".join(words[(i * 7 + j * 3) % len(words)] for j in range(k))
out.write("""<!doctype html><html lang=en><head><meta charset=utf-8><title>Synthetic Standard</title><style>
body{margin:2em auto;max-width:60em;font:16px/1.5 sans-serif;color:#222}
h2,h3,h4{font-weight:600;margin:1em 0 .5em} h2{font-size:150%} h3{font-size:125%}
pre{background:#f6f8fa;padding:1em;overflow:auto} code{font-family:monospace;color:#005a9c}
dfn{font-style:italic;font-weight:600} a{color:#034575;text-decoration:none} a:hover{text-decoration:underline}
.note{border-left:.25em solid #52e052;background:#e9fbe9;padding:.5em 1em;margin:1em 0}
.example{border-left:.25em solid #e0cb52;background:#fcfaee;padding:.5em 1em;margin:1em 0}
table{border-collapse:collapse;margin:1em 0} td,th{border:1px solid #bbb;padding:.2em .5em}
ol.algorithm li{margin:.25em 0} .toc li{list-style:none}
</style></head><body><header><h1>Synthetic Standard</h1></header><main>
""")
for i in range(n):
    if i % 40 == 0:
        out.write(f'<section id=s{i//40}><h2 id=h{i}>{i//40+1} {sentence(i,4)}</h2>')
    out.write(f'<section id=ss{i}><h3 id=t{i}><a href=#t{i}>{i//40+1}.{i%40+1}</a> {sentence(i,3)}</h3>')
    for p in range(3):
        out.write(f'<p>{sentence(i+p,18)} <a href=#t{(i*13+p)%n}>{sentence(i+1,2)}</a> <code>{words[(i+p)%len(words)]}</code> '
                  f'<dfn id=d{i}_{p}>{words[(i*3+p)%len(words)]}</dfn> {sentence(i+p+2,26)} <span class=rfc2119>must</span> {sentence(i+p+5,12)}.</p>')
    out.write('<ol class=algorithm>')
    for s in range(6):
        out.write(f'<li><p>Let <var>x{s}</var> be {sentence(i+s,9)} <a href=#t{(i+s)%n}><code>{words[s%len(words)]}</code></a>.</p></li>')
    out.write('</ol>')
    if i % 3 == 0:
        out.write(f'<pre><code>{chr(10).join(sentence(i+l,6) for l in range(5))}</code></pre>')
    if i % 4 == 0:
        out.write(f'<div class=note><p>{sentence(i,30)}</p></div>')
    if i % 7 == 0:
        out.write('<table><thead><tr><th>Name<th>Type<th>Default</thead><tbody>')
        for r in range(6):
            out.write(f'<tr><td><code>{words[r]}</code><td>{words[(r+3)%len(words)]}<td>{r}')
        out.write('</tbody></table>')
    out.write('</section>')
    if i % 40 == 39:
        out.write('</section>')
out.write("</main></body></html>\n")
