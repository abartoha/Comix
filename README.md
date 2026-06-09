![](Comix/logo.png)

# Comix

A fast, lightweight, and straightforward comic book reader built with C# and WPF. It handles digital comic archives seamlessly, focusing on speed, smooth navigation, and smart page layouts.

![](cover.png)
![](jojo.png)

---

## Features

* 📦 **Format Support:** Native reading of `.cbz` (ZIP) and `.cbr` (RAR) comic archives.
* 📖 **Smart Spread Layouts:** Toggle between single-page and double-page view modes. The engine automatically handles cover positioning and dynamically isolates wide/panoramic double-page scans so your layouts never break.
* ⚡ **Lazy Header Measurements:** Comic page geometries are measured using header-only decoding. Layouts build instantly without wasting memory on full image rendering up-to-front.
* 🖼️ **Async Thumbnail Strip:** A collapsible sidebar generates page thumbnails in the background, keeping the UI completely fluid and responsive.
* 🔍 **Smooth Pan & Zoom:** Full cursor-centric mouse wheel zooming, double-click toggles, and click-and-drag panning across massive high-resolution pages.
* 🚀 **Drag & Drop:** Drop any comic archive directly into the viewport to start reading instantly.

---

## Keyboard Shortcuts

| Key Bindings | Action |
| :--- | :--- |
| `Ctrl + O` | Open Comic File |
| `Right Arrow` / `Space` / `Page Down` | Next Page / Spread |
| `Left Arrow` / `BackSpace` / `Page Up` | Previous Page / Spread |
| `Home` / `End` | Jump to First / Last Page |
| `+` / `-` / `Mouse Wheel` | Zoom In / Zoom Out |
| `F` | Fit to Page |
| `W` | Fit to Width |
| `1` / `NumPad1` | Reset Zoom to 100% |
| `D` | Toggle Double-Page Mode |
| `T` | Toggle Thumbnail Sidebar View |
| `Double Click` | Toggle between Free Zoom and Fit Page |

---

## Technical Stack

* **Development Environment:** Visual Studio 2019
* **Language Version:** C# 8.0
* **Target Framework:** .NET Framework 4.7.2
* **UI Framework:** WPF (Windows Presentation Foundation)
* **Core Dependencies:** `SharpCompress` (for handling RAR-based `.cbr` streams safely)

---

## Getting Started

1. Open `Comix.sln` inside Visual Studio 2019.
2. Restore NuGet Packages (if `SharpCompress` isn't pulled automatically).
3. Switch the build configuration dropdown from **Debug** to **Release** for optimized image decoding performance.
4. Press `F5` to build and run. Feel free to drag any `.cbz` or `.cbr` file onto the window workspace to test.