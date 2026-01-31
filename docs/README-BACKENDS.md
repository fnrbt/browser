# Toy Browser Engine - Multi-Backend Support

The toy browser engine now supports **two rendering backends**:

1. **SkiaSharp** (native .NET) - for tests and PNG output
2. **HTML Canvas** (browser) - for running in the web via Fable

## Architecture

```
DrawOp.fs (backend-agnostic operations)
    ├─> SkiaBackend.fs  (native .NET → PNG files)
    └─> CanvasBackend.fs (Fable → HTML Canvas)
```

All rendering code (`Paint.fs`, `DamageTracker.fs`) generates `DrawOp` lists that work with both backends.

## Running Natively (.NET + SkiaSharp)

```bash
# Build
dotnet build

# Run tests
dotnet fsi test-mutable-browser.fsx

# Generates frame-*.png files
```

## Running in Browser (Fable + Canvas)

```bash
# Compile F# → JavaScript
dotnet fable Browser.fsproj -o build --noCache

# Serve the page
python3 -m http.server 8080

# Open browser
open http://localhost:8080/index.html
```

## File Structure

**Common (both backends):**
- `DrawOp.fs` - Drawing operations (SetFillColor, FillRect, etc.)
- `Dom.fs`, `MutableDom.fs` - DOM with dirty tracking
- `HtmlParser.fs`, `CssParser.fs` - Parsing
- `Layout.fs`, `IncrementalLayout.fs` - Layout engine
- `DamageTracker.fs` - Damage tracking and clipped painting
- `Paint.fs` - Generate DrawOp lists from layout

**Native backend:**
- `SkiaBackend.fs` - Execute DrawOps with SkiaSharp
- `Program.fs` - Native entry point
- Output: PNG files

**Web backend:**
- `CanvasBackend.fs` - Execute DrawOps with HTML Canvas
- `BrowserApp.fs` - Web entry point
- Output: Rendered canvas in browser

## Project Configuration

The `.fsproj` conditionally includes files based on compilation mode:

- `.NET build`: includes `SkiaBackend.fs` + `Program.fs`
- `Fable build`: includes `CanvasBackend.fs` + `BrowserApp.fs`

Both modes share the core engine (layout, paint, damage tracking).

## Demo Page

The web demo (`index.html`) shows:
- Mutable DOM with dirty tracking
- Incremental layout with caching
- DrawOp abstraction
- Canvas rendering

Try opening browser dev tools to see console output:
- "Layout computed: N nodes"
- "Draw ops: N"
- "Rendered to canvas!"
