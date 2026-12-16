/// Default user-agent stylesheet applied before page styles
module Browser.UserAgentCss

let css = """
/* === User-Agent Stylesheet === */

/* Root/document */
/* The document's default font and colour are set on the root, where they act as initial
   values: on body they beat what body inherits, and html { font-family: ... } (MDN) never
   reached the text. */
html {
    display: block;
    font-family: "Times New Roman", Times, serif;
    font-size: 16px;
    color: black;
}
body {
    display: block;
    margin: 8px;
}

/* Block elements */
div, p, main, section, article, aside, nav, header, footer, figure, figcaption,
blockquote, pre, hr, address, details, center,
fieldset, legend, form, menu, dir, listing, xmp, plaintext, search, dialog { display: block; }
summary { display: list-item; list-style-type: disclosure-closed; }
details[open] > summary { list-style-type: disclosure-open; }
/* dialog (HTML §15.3.12). A non-modal open dialog stays in its place in the flow; a modal one
   is in the top layer, fixed and centred in the viewport, over its ::backdrop. */
dialog:not([open]) { display: none; }
dialog { border: 3px solid black; padding: 1em; background-color: white; color: black; }
dialog:modal { position: fixed; top: 0; right: 0; bottom: 0; left: 0; margin: auto; width: fit-content; height: fit-content;
               overflow: auto; max-width: calc(100% - 6px - 2em); max-height: calc(100% - 6px - 2em); }
::backdrop { position: fixed; top: 0; right: 0; bottom: 0; left: 0; background: rgba(0, 0, 0, 0.1); }
center { text-align: center; }
address { font-style: italic; }

/* Fieldset / legend */
fieldset { margin-left: 2px; margin-right: 2px; padding-top: 0.35em; padding-bottom: 0.625em; padding-left: 0.75em; padding-right: 0.75em; border: 2px groove #c0c0c0; }
legend { padding-left: 2px; padding-right: 2px; }

/* Headings */
/* Heading font-size and block margins use em so they scale with the inherited
   base font-size. */
h1 { display: block; font-size: 2em; font-weight: bold; margin-top: 0.67em; margin-bottom: 0.67em; }
h2 { display: block; font-size: 1.5em; font-weight: bold; margin-top: 0.83em; margin-bottom: 0.83em; }
h3 { display: block; font-size: 1.1875em; font-weight: bold; margin-top: 1em; margin-bottom: 1em; }
h4 { display: block; font-size: 1em; font-weight: bold; margin-top: 1.33em; margin-bottom: 1.33em; }
h5 { display: block; font-size: 0.8125em; font-weight: bold; margin-top: 1.67em; margin-bottom: 1.67em; }
h6 { display: block; font-size: 0.6875em; font-weight: bold; margin-top: 2.33em; margin-bottom: 2.33em; }

/* Paragraphs */
p { margin-top: 1em; margin-bottom: 1em; }

/* Lists */
ul, ol { display: block; margin-top: 1em; margin-bottom: 1em; padding-left: 40px; }
li { display: list-item; }
ul { list-style-type: disc; }
ol { list-style-type: decimal; }
/* Nested lists: no extra block margins, and disc -> circle -> square progression */
ul ul, ul ol, ol ul, ol ol { margin-top: 0; margin-bottom: 0; }
ul ul { list-style-type: circle; }
ul ul ul { list-style-type: square; }

/* Definition lists */
dl { display: block; margin-top: 1em; margin-bottom: 1em; }
dt { display: block; }
dd { display: block; margin-left: 40px; }

/* Inline elements */
a, span, strong, b, em, i, u, s, strike, del, small, sub, sup, code, kbd, samp,
abbr, cite, dfn, mark, q, time, var, label, font, big, tt, nobr, bdo, bdi, data,
wbr, ruby, rt, rp, output, meter, progress, map, ins { display: inline; }
strong, b { font-weight: bold; }
em, i { font-style: italic; }
u { text-decoration: underline; }
s, strike, del { text-decoration: line-through; }
mark { background-color: #ffff00; color: #000000; }
big { font-size: larger; }
small { font-size: smaller; }
sub { font-size: 13px; }
sup { font-size: 13px; }
code, kbd, samp { font-family: monospace; font-size: 14px; }
pre { display: block; font-family: monospace; font-size: 14px; white-space: pre; margin-top: 1em; margin-bottom: 1em; }
pre[wrap] { white-space: pre-wrap; }
nobr { white-space: nowrap; }
q::before { content: open-quote; }
q::after { content: close-quote; }
abbr[title] { text-decoration: underline dotted; }

/* Links */
a:link { color: #0000ee; text-decoration: underline; }

/* Horizontal rule */
hr { display: block; margin-top: 8px; margin-bottom: 8px; border: 1px inset #808080; }

/* Blockquote */
blockquote { margin-top: 1em; margin-bottom: 1em; margin-left: 40px; margin-right: 40px; }

/* Table elements */
table { display: table; border-collapse: separate; text-align: left; }
tr { display: table-row; }
td, th { display: table-cell; }
th { font-weight: bold; text-align: center; }
thead { display: table-header-group; }
tbody { display: table-row-group; }
tfoot { display: table-footer-group; }
caption { display: table-caption; text-align: center; }
col { display: table-column; }
colgroup { display: table-column-group; }

/* Form elements */
input, textarea, select, button { font-family: inherit; font-size: inherit; }
input, textarea, select, button { display: inline-block; }
/* Form controls size with the border box so width/height include padding+border. */
input, textarea, select, button { box-sizing: border-box; }
button { text-align: center; }
/* Button chrome is ordinary CSS, so author background / border rules replace it as they do in browsers. */
button { background-color: rgb(240, 240, 240); border: 1px solid rgb(169, 169, 169); }
textarea { white-space: pre-wrap; }
/* The textarea's frame and field are ordinary CSS, as the button's are. */
textarea { border: 1px solid rgb(169, 169, 169); background-color: white; }
input { border: 1px solid rgb(169, 169, 169); background-color: white; }
input[type="checkbox" i], input[type="radio" i] { border: none; background-color: transparent; }
/* A hidden input is never rendered; progress and meter are 10em by 1em gauges painted as chrome. */
input[type="hidden" i] { display: none; }
meter, progress { display: inline-block; width: 10em; height: 1em; vertical-align: middle; box-sizing: border-box; }

/* Hidden elements */
head, title, meta, link, style, script, source, track, param, area,
template, base, datalist, noframes, rp { display: none; }
/* The global hidden="" attribute removes the element from rendering. */
[hidden] { display: none; }
/* The dir attribute sets the inline base direction (inherited). */
[dir="ltr" i] { direction: ltr; }
[dir="rtl" i] { direction: rtl; }
bdo { unicode-bidi: bidi-override; }
bdi { unicode-bidi: isolate; }
/* <option> content is painted by the <select> chrome itself (just the selected one).
   Hide options so they don't also render below the select as a list. */
option, optgroup { display: none; }
/* Scripting is always enabled, so noscript fallback content must not render. */
noscript { display: none !important; }

/* Misc */
img { display: inline-block; }
br { display: inline; }

/* MathML */
math { display: inline-block; font-family: "STIX Two Math", "Latin Modern Math", serif; font-size: inherit; }
mi, mn, mo, mtext, ms, mspace, mrow, mfrac, msub, msup, msubsup, msqrt, mroot,
mover, munder, munderover, mfenced, mtable, mtr, mtd, menclose, mmultiscripts,
mprescripts, none, merror, mpadded, mphantom, mstyle, semantics, annotation,
annotation-xml, mlabeledtr { display: inline; }
"""
