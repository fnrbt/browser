# Browser Engine - Windowed Application

## Overview

The windowed application provides a live interactive view of the browser engine, essential for testing time-dependent features like:

- **CSS Transitions** - Smooth property animations over time
- **:hover Pseudo-classes** - Interactive styling on mouse hover
- **Animations** - Frame-by-frame rendering
- **Mouse tracking** - Real-time interaction

## Running the App

```bash
# Build and run
dotnet run --project BrowserWindow.fsproj

# Or run the compiled binary
dotnet bin/Debug/net10.0/BrowserWindow.dll
```

**Requirements:**
- X11 display server (Linux/macOS) or Windows desktop environment
- For SSH/remote: Set up X11 forwarding with `ssh -X` or use VNC

## Architecture

### Components

**BrowserControl** - Custom Avalonia Image control that:
- Renders browser DrawOps to a SkiaSharp surface
- Converts to Avalonia bitmap for display
- Tracks mouse position
- Provides animation timer (60 FPS)

**MainWindow** - Application window that:
- Hosts the BrowserControl
- Handles mouse events
- Displays mouse position in title bar
- Loads HTML content

### Rendering Flow

```
HTML → DOM → StyleTree → LayoutBox → DrawOps → SkiaSharp → Avalonia Bitmap → Window
```

## Time-Dependent Features

The app includes infrastructure for:

1. **Animation Loop** (currently disabled)
   ```fsharp
   timer.Interval <- TimeSpan.FromMilliseconds(16.0) // 60 FPS
   timer.Tick.Add(fun _ -> browserControl.Render())
   timer.Start() // Uncomment when animations are active
   ```

2. **Mouse Tracking** (active)
   - Mouse position available via `browserControl.MousePos`
   - Can trigger :hover state changes and re-render

3. **Hot Reload** (ready to add)
   - `LoadContent()` can be called anytime to update display
   - File watcher can trigger reloads on HTML changes

## Current Demo

The window displays:
- Text shadow on heading
- Box shadows with different blur/spread
- Opacity effects
- Border radius
- Z-index stacking
- Real-time mouse position tracking

## Next Steps

To enable interactive features:

1. **Implement :hover states**
   - Add hit-testing in Paint module
   - Match mouse position to LayoutBox coordinates
   - Apply pseudo-class styles when hovered
   - Re-render on mouse move

2. **Implement CSS transitions**
   - Track property changes over time
   - Interpolate values using easing functions
   - Enable animation timer
   - Re-render each frame

3. **Add hot-reload**
   - Watch HTML file for changes
   - Reload and re-render automatically
   - Useful for rapid development

## Usage Example

```fsharp
// Create window
let window = MainWindow()

// Load custom HTML
window.LoadContent()

// Start animation (when transitions are implemented)
// timer.Start()

// Mouse position is always available
let (x, y) = browserControl.MousePos
```

## Performance

- **Current**: Static rendering, no continuous updates
- **With animations**: 60 FPS (16ms per frame)
- **Rendering**: SkiaSharp hardware-accelerated (when available)

## Platform Support

- **Linux**: Avalonia + X11/Wayland
- **macOS**: Avalonia + Quartz
- **Windows**: Avalonia + Direct2D

Cross-platform by design - same code runs everywhere.
