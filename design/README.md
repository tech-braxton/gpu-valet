# GPU Valet Design System

Visual identity, colour tokens, typography, spacing, and icon rules for **GPU Valet** (MIT license).

## Brand Mark: Valet Tag

GPU Valet's mark is a navy **valet key tag** with brushed-brass trim and a bold white **P**, echoing the app's core job: parking a laptop's NVIDIA GPU cleanly when it is not needed and bringing it back when asked.

### Vector sources

All icon artwork is original vector geometry (MIT license, zero third-party artwork or non-Windows fonts):

- [`logo/valet-tag-256.svg`](logo/valet-tag-256.svg) — Hero artwork (256 px) with brushed-brass split key ring, inner machined bevel, collar line, and stall bar.
- [`logo/valet-tag-48.svg`](logo/valet-tag-48.svg) — Medium optical tier (40, 48, 64 px) with simplified bold brass key ring and no fine inner border.
- [`logo/valet-tag-32.svg`](logo/valet-tag-32.svg) — Small optical tier (24, 32 px) without the key ring, using a brighter cobalt-navy fill and crisp outer edge so it stays visible on dark backgrounds.
- [`logo/valet-tag-20.svg`](logo/valet-tag-20.svg) — Hand-redrawn 20×20 pixel grid (125% DPI): simple brass eyelet dot, oversized white **P**, and full-pixel brass stall bar.
- [`logo/valet-tag-16.svg`](logo/valet-tag-16.svg) — Hand-redrawn 16×16 pixel grid (100% DPI): no fine lines or inner border, 8 px-tall white **P**, 2×1 px brass eyelet dot, 1 full-pixel brass stall bar, and crisp cobalt rim.
- [`logo/valet-tag-monochrome.svg`](logo/valet-tag-monochrome.svg) — Single-colour knockout silhouette.
- [`valet-tag-overview.svg`](valet-tag-overview.svg) / [`valet-tag-overview.png`](valet-tag-overview.png) — Full specification board showing all 8 `.ico` sizes on light and dark and all 7 tray icons at 16–48 px.

### Multi-resolution `.ico`

`src/GpuValet.App/Assets/GpuValet.ico` is compiled directly into `GpuValet.exe` as both the Win32 `<ApplicationIcon>` and an embedded manifest resource for the WPF window icon (no external files at run time). It bundles all eight standard Windows sizes:

| Sizes (px) | Optical tier | Notes |
|---|---|---|
| `16` | Micro 16×16 | Exact pixel grid; 32-bit BGRA DIB + AND mask; cobalt rim `#7098E0` |
| `20` | Micro 20×20 | Redrawn for 125% DPI; 32-bit BGRA DIB + AND mask |
| `24`, `32` | Small | Key ring omitted so the **P** stays bold; cobalt rim `#678FD9` |
| `40`, `48`, `64` | Medium | Bold simplified brass key ring; no fine inner hairline |
| `256` | Hero | Full brushed-brass split key ring, bevel, and collar rule; 32-bit RGBA PNG |

**Installer:** Inno Setup can reference `src\GpuValet.App\Assets\GpuValet.ico` for `SetupIconFile`. The Start menu shortcut and `UninstallDisplayIcon={app}\GpuValet.exe` automatically inherit the embedded executable icon.

### Cohesive tray icon family

Every notification-area icon keeps the chamfered **Valet Tag** outline so all states read as one family, adapts automatically to Windows' taskbar theme (`SystemUsesLightTheme` / High Contrast) and DPI (`SM_CXSMICON`, 16–48 px for 100%–300% scaling), and remains distinguishable **without colour**:

| State | Silhouette (no colour needed) | Light taskbar | Dark taskbar |
|---|---|---|---|
| **Active (Normal)** | Empty open tag outline + eyelet dot | `#1D3B73` | `#A6C4FF` |
| **Parked (off)** | Solid filled tag + bold **P** cutout + stall bar | `#0B5E73` / `#FFFFFF` / `#E8BC66` | `#5CD4EE` / `#0E1726` |
| **Parked (turning off)** | Tag outline with lower half filled | `#234B82` | `#8DC0F5` |
| **Busy / Trial** | Tag outline + double chevrons (`>>`) | `#43399E` | `#BEB8FF` |
| **Warning** | Outlined tag + bold `!` | `#A64400` | `#FFB067` |
| **Attention (Error)** | Solid filled tag + bold `!` cutout | `#A61C1C` | `#FF867C` |
| **Disconnected** | Outlined tag + diagonal slash (`/`) | `#4D5C70` | `#B8C4D6` |

## Colours

Valet Navy anchors primary actions, Ocean Cyan signals a confirmed parked/off GPU, and Brushed Brass is reserved strictly for small non-semantic brand touches (logo trim and the active navigation indicator). Warnings use distinct burnt-orange/terracotta tones so a warning never resembles brass decoration. Live Windows High Contrast binds exclusively to `SystemColors.*`.

Every text/surface pair meets or exceeds WCAG 2.1 **4.5:1** contrast (verified automatically in `App.Tests`).

| Token | Light | Dark | High Contrast (fixed test / live) |
|---|---|---|---|
| Canvas (`SurfaceCanvasBrush`) | `#F3F5F9` | `#12161F` | `#000000` / `SystemColors.WindowBrush` |
| Card (`SurfaceCardBrush`) | `#FFFFFF` | `#1A202C` | `#000000` / `SystemColors.WindowBrush` |
| Inset (`SurfaceSubtleBrush`) | `#EEF2F7` | `#222A3A` | `#000000` / `SystemColors.WindowBrush` |
| Primary ink (`InkPrimaryBrush`) | `#131C2B` | `#F1F5FA` | `#FFFFFF` / `SystemColors.WindowTextBrush` |
| Secondary ink (`InkSecondaryBrush`) | `#475569` | `#B0BDD0` | `#FFFFFF` / `SystemColors.WindowTextBrush` |
| Primary accent (`AccentBrush`) | `#1D3B73` | `#82ADF8` | `#1AEBFF` / `SystemColors.HighlightBrush` |
| Accent ink (`AccentTextBrush`) | `#FFFFFF` | `#0B1322` | `#000000` / `SystemColors.HighlightTextBrush` |
| Brand trim (`BrandTrimBrush`) | `#C79434` | `#E3B65E` | `#1AEBFF` / `SystemColors.HotTrackBrush` |
| Parked (off) badge (`Fg` / `Bg`) | `#0A5466` / `#E3F4F8` | `#8EE0F2` / `#123642` | `#1AEBFF` / `#000000` |
| Warning badge (`Fg` / `Bg`) | `#9A3D00` / `#FFF1E6` | `#FFB074` / `#3B200E` | `#FFFF00` / `#000000` |
| Error badge (`Fg` / `Bg`) | `#991B1B` / `#FDECEC` | `#FFA8A1` / `#401A1C` | `#FF8080` / `#000000` |

## Typography, Spacing, and Motion

- **Typeface:** Windows `Segoe UI` (UI) and `Consolas` (diagnostics / recovery command).
- **Scale:** Hero state headline `20 px SemiBold` (26 px line height), section headings `18 px SemiBold`, subheadings `14 px SemiBold`, body `13 px Regular` (19.5 px line height), secondary copy `12.5 px`, captions/pills `11.5–12 px`, live battery draw `22 px SemiBold`.
- **Layout rhythm:** Default window `580 × 560` (min `400 × 460`), page padding `20, 18`, card padding `20, 18`, card radius `12 px`, card gap `14 px`, button radius `7 px` (`MinHeight` 38 px primary / 35 px secondary).
- **Motion:** Subtle one-shot transitions (140–170 ms cubic ease-out) on page switch and status badge change only. Immediately disabled and snapped to rest while the trial measures or whenever Windows animations (`SystemParameters.ClientAreaAnimation`) are turned off.

## What Not to Do

- **Never use NVIDIA green** or eye motifs anywhere in the icon, tray, or UI.
- **Never use brushed brass for warnings, alerts, or body text** — brass is small brand trim only, and warnings must always read clearly as warnings (burnt orange + `!` triangle).
- **Never scale the 256 px key-ring artwork straight down to 16 or 20 px** — always use the redrawn micro SVGs or the multi-size `.ico`.
- **Never drop the Valet Tag outline from a tray state** or communicate a state by colour alone.
- **Never place the navy tag on a dark surface without its cobalt rim** (`#678FD9`–`#7299E2`) or brighter dark-mode fill.
- **Never stretch, rotate, or add drop shadows or text slogans inside the mark.**
