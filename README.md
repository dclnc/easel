# Easel

A fast, private image editor for Windows: layers, selections, brushes, adjustments and filters. No ads, no accounts, and your images never leave your computer.

![Easel](docs/easel.png)

Easel saves your work as layered project files (`.ppee`) that keep every layer, its position and any text editable.

## Install

Run **`Easel-Setup-2.1.1.exe`** (build it with `.\build.ps1`; it lands in `dist\`).

- Installs for your account only, into `%LOCALAPPDATA%\Programs\Easel`. No administrator rights are needed.
- Adds a Start menu entry, opens `.ppee` projects with Easel, and puts Easel in **Open with** for images. It does not change your default image viewer.
- Uninstall from **Settings › Apps › Installed apps**, or run `Uninstall.exe` in the install folder. This removes the app, its shortcuts and its file associations. Your images and projects are not touched.
- `Easel-Setup-2.1.1.exe /quiet` installs without showing a window; `Uninstall.exe /quiet` removes it the same way.

The installer is not code-signed, so Windows SmartScreen may ask for confirmation the first time (**More info › Run anyway**).

Prefer not to install? The folder `dist\app` is the complete app: copy it anywhere and run `Easel.exe`.

Requires 64-bit Windows 10 (version 1809 or later) or Windows 11. Everything else, including the .NET runtime, is inside the app.

## Features

| Area | What's there |
|---|---|
| **Files** | Open PNG, JPG, WebP, GIF, BMP, TIFF, ICO, HEIC/AVIF (with the Windows codecs installed) and SVG. Drag and drop, paste (Ctrl+V), or double-click a file in Explorer. Open a file as a new layer. Several documents in tabs. Save and reopen layered projects (`.ppee`). Export to PNG, JPG or WebP with a quality setting. |
| **Layers** | New, duplicate, delete, rename, drag to reorder, show and hide, opacity, 16 blend modes, merge down, merge visible, flatten, layer via copy or cut, editable text layers using any installed font. |
| **Tools** | Move (drag selected pixels, auto-select a layer, nudge with arrow keys), rectangle, ellipse and lasso select, magic wand, crop, eyedropper, brush (pen pressure), eraser, clone stamp, paint bucket, gradient (linear or radial), text, shapes (rectangle, rounded, ellipse, line, arrow), hand, zoom. |
| **Selections** | Add, subtract or intersect (Shift/Alt), select all, inverse, select a layer's pixels, feather, expand, contract. Painting, fills and filters stay inside the selection. |
| **Edit** | 50 steps of undo and redo with a clickable History panel. Cut, copy, copy merged and paste (to and from other apps, keeping transparency). Clear, fill. Free transform: scale, rotate and move, with Shift to constrain. |
| **Image** | Image size, canvas size (with anchor), rotate 90°/180°, flip, crop to selection, trim transparent pixels. |
| **Adjustments** | Brightness/Contrast, Levels, Exposure, Hue/Saturation (with colorize), Vibrance, Color Balance, Invert, Desaturate, Sepia, Threshold, Posterize. All have a live preview. |
| **Filters** | Gaussian Blur, Unsharp Mask, Sharpen, Add Noise, Pixelate, Vignette, Emboss, Find Edges. |

Press **F1** in the app for the full list of keyboard shortcuts. The main ones:

| | |
|---|---|
| Tools | `V` move · `M` select · `L` lasso · `W` wand · `C` crop · `I` eyedropper · `B` brush · `E` eraser · `S` clone · `G` bucket/gradient · `T` text · `U` shape · `H` hand · `Z` zoom |
| Brush size | `[` / `]` |
| Colours | `X` swap · `D` reset |
| Pan / zoom | Hold `Space` and drag (or use the middle mouse button) · mouse wheel zooms · Shift/Alt + wheel scrolls · `Ctrl+0` fits the image · `Ctrl+1` shows it at 100% |
| Edit | `Ctrl+Z` / `Ctrl+Shift+Z` undo/redo · `Ctrl+T` free transform · `Ctrl+A` / `Ctrl+D` select all / deselect · `Del` clear · `Alt+Backspace` fill |
| File | `Ctrl+N` new · `Ctrl+O` open · `Ctrl+S` save project · `Ctrl+Shift+S` export · `Ctrl+W` close |

`Ctrl+Alt+N`, `Ctrl+Alt+T` and `Ctrl+Alt+W` work as alternatives to `Ctrl+N`, `Ctrl+T` and `Ctrl+W`.

## Highlights

**Speed.** Pixels live in plain memory and are processed on every core, with SIMD where it pays.

- Only the part of the image that changed is recomposited, and only layers that touch it are read. A brush dab on a 24-megapixel document costs about 1 ms including the repaint.
- Zoomed-out views draw from a half-size pyramid of the composite, so panning a huge image stays smooth and alias-free.
- Layers are only as large as their content. A shape, pasted image or lifted selection never allocates a full document of transparent pixels, which also keeps undo history small.
- Filters preview on a background thread and never block the sliders; the newest setting always wins.
- Gaussian blur is three exact box passes on integers (about 0.1 s for 12 megapixels at any radius).
- Projects save with every layer compressed in parallel, and are written to a temporary file first so a failed save never damages the previous one.

**Reliability.**

- Projects and images larger than the app can handle are refused with a clear message instead of failing halfway (limits: 16384 px per side, 100 megapixels).
- Photos taken in portrait orientation open the right way up (EXIF orientation).
- SVG and project files can never trigger a network request.
- A free transform that would blow a layer up to an absurd size is clipped instead of exhausting memory.
- Dialogs report bad input inside the dialog and keep what you typed.

**Native conveniences.** Real Open/Save dialogs, file associations, one window that takes over files opened from Explorer, clipboard images with transparency, per-monitor DPI, pen pressure, and every installed font in the text tool.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) (`winget install Microsoft.DotNet.SDK.10`), or an unpacked copy of it in `.tools\dotnet`.

```powershell
.\build.ps1
```

This runs the engine tests, publishes the app to `dist\app` (self-contained, x64, ReadyToRun) and builds `dist\Easel-Setup-2.1.1.exe`. During development:

```powershell
dotnet run --project src\Easel -c Release
```

```powershell
dotnet run --project tests\Easel.SelfTest -c Release -- --bench
```

`Easel.exe --selfcheck <folder>` drives the real window through every tool, dialog, menu and filter, writes screenshots and a pass/fail report into the folder, and exits with the number of failures.

## How it's built

C# and WPF on .NET 10, with [SkiaSharp](https://github.com/mono/SkiaSharp) for vector drawing and image codecs and [Svg.Skia](https://github.com/wieslawsoltes/Svg.Skia) for SVG. The pixel engine is hand-written.

```
src/Easel/
  Core/             the engine: no UI code
    Surface.cs        premultiplied BGRA pixels in pinned memory
    Mask.cs           8-bit selections: combine, feather, grow, outline
    Layer.cs          a positioned surface, or a text layer
    Doc.cs            layer stack, dirty-rect compositor, history, geometry
    ViewBlit.cs       draws the document into the viewport (zoom, checkerboard, ants)
    Filters.cs        adjustments and filters
    Blur.cs           Gaussian blur
    Resample.cs       scaling, rotation, mip levels
    SurfaceOps.cs     flood fill, masked fill and copy, clone stamping
    TextRenderer.cs   text layers
  IO/               image decode/encode, .ppee projects
  Tools/            one class per tool, plus free transform
  UI/               app style (AppStyle, a shared copy) and theme, icons, viewport element, dialogs, colour picker
  MainWindow.*.cs   the editor: documents, view and input, commands, panels, dialogs
installer/          Setup.cs: the installer and uninstaller (one small program), AppForms.cs: its look
tests/Easel.SelfTest  headless engine tests and benchmarks
src/Easel/Assets/   the app icon, made in the Icon Design project
```

**Undo.** History entries are full snapshots of the document. They stay cheap because they share layer surfaces: a surface is never modified once it is in history. Each edit first swaps in a fresh copy (`Layer.Mutable()` / `CoverRect()` / `PrepareForPaint()`), so unchanged layers cost nothing to keep. History is capped at 50 steps and a quarter of the machine's memory.

**Selections** are document-sized 8-bit masks. The marching ants are computed once per selection change, as edge segments, so they stay crisp at any zoom level.

**Rendering.** The viewport is a bitmap with one pixel per device pixel. Each frame recomposites the dirty rectangle in parallel bands, refreshes the affected part of the zoom pyramid, and blits the visible region; frames are only drawn when something changed.
