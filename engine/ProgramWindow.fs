/// Entry point for interactive browser window
module Browser.ProgramWindow

open Browser.InteractiveWindow

let demoHtml = """
<div class="container">
    <h1>Interactive Browser</h1>
    <p>Move your mouse over the buttons to see hover effects!</p>

    <div class="buttons">
        <button class="btn primary">Primary Button</button>
        <button class="btn secondary">Secondary</button>
        <button class="btn danger">Danger</button>
    </div>

    <div class="card">
        <h2>Card Title</h2>
        <p>This card has hover effects. Try hovering over it!</p>
    </div>

    <div class="links">
        <a href="#">Link One</a>
        <a href="#">Link Two</a>
        <a href="#">Link Three</a>
    </div>
</div>
"""

let demoCss = """
body { font-family: Arial, sans-serif; }

.container {
    padding: 30px;
    max-width: 600px;
}

h1 {
    color: #2c3e50;
    margin-bottom: 10px;
}

h2 {
    color: #34495e;
    margin: 0 0 10px 0;
}

p {
    color: #7f8c8d;
    line-height: 1.6;
}

.buttons {
    display: flex;
    gap: 10px;
    margin: 20px 0;
}

.btn {
    padding: 12px 24px;
    border-radius: 6px;
    font-size: 14px;
    cursor: pointer;
}

.btn.primary {
    background: #3498db;
    color: white;
}

.btn.primary:hover {
    background: #2980b9;
}

.btn.primary:active {
    background: #1c5980;
}

.btn.secondary {
    background: #95a5a6;
    color: white;
}

.btn.secondary:hover {
    background: #7f8c8d;
}

.btn.danger {
    background: #e74c3c;
    color: white;
}

.btn.danger:hover {
    background: #c0392b;
}

.card {
    background: #ecf0f1;
    padding: 20px;
    border-radius: 8px;
    margin: 20px 0;
    box-shadow: 0 2px 4px rgba(0,0,0,0.1);
}

.card:hover {
    background: #d5dbdb;
    box-shadow: 0 4px 8px rgba(0,0,0,0.15);
}

.links {
    display: flex;
    gap: 20px;
    margin-top: 20px;
}

a {
    color: #3498db;
    text-decoration: underline;
}

a:hover {
    color: #e74c3c;
}

a:active {
    color: #8e44ad;
}
"""

[<EntryPoint>]
[<System.STAThread>]
let main args =
    Browser.FontCache.installLayoutMeasurer ()
    let (html, css) =
        if args.Length > 0 && System.IO.File.Exists(args.[0]) then
            let content = System.IO.File.ReadAllText(args.[0])
            // Extract CSS from <style> tags
            let styleStart = content.IndexOf("<style>")
            let styleEnd = content.IndexOf("</style>")
            if styleStart >= 0 && styleEnd > styleStart then
                let extractedCss = content.Substring(styleStart + 7, styleEnd - styleStart - 7)
                let cleanHtml = content.Substring(0, styleStart) + content.Substring(styleEnd + 8)
                (cleanHtml, extractedCss)
            else
                (content, "")
        else
            (demoHtml, demoCss)

    run html css
    0
