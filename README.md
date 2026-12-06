# TerraSurvey

*English version. Русская версия: [README.ru.md](README.ru.md).*

A desktop application for processing survey data: **surfaces and volumes** + **point clouds**.
The core is written in C# (.NET 10) with no external dependencies. The user interface is a local web UI built on
Three.js (WebGL) and served by an embedded Kestrel server. The application starts like a regular program and opens
the browser window by itself. The interface is bilingual — **English and Russian**, switched with the EN / RU buttons
in the top-right corner (the choice is remembered).

![Demo project](docs/screenshots/demo-en.png)

![Cut/fill map](docs/screenshots/cutfill-en.png)

## Features

### Surfaces and volumes
| Feature | Implementation |
|---|---|
| Surface from a 3D model | import OBJ / PLY (with faces) / LandXML → "From 3D model" surface, optional 2.5D re-triangulation |
| Regular surface | Delaunay TIN (sweep-hull, O(n log n)) from point cloud groups + breaklines; grid thinning |
| Interpolated surface | regular grid, IDW (power, number of neighbours, search radius) |
| DSM (digital surface model) | maximum per cell, small gaps filled |
| DTM (digital terrain model) | class 2 points or a progressive morphological ground filter (Zhang, 2003) |
| Adding and removing objects | surface members (clouds, lines) with automatic rebuild |
| Cutting out objects | removes triangles inside a polygon, optionally filling the hole |
| Trimming, deleting, filling voids | trim to boundary; delete long edges along the border and inside a polygon; ear-clipping of holes with an area limit; edit history with undo |
| Contours | contour lines with index contours and labels, DXF export (3D polylines + TEXT) |
| Volumes: stockpile, to a point, to an elevation | exact prismoidal method (integral of a piecewise-linear function over each triangle); stockpile base — least-squares plane / minimum / mean perimeter elevation |
| Volumes between surfaces | grid method with a given cell size, inside a boundary |
| Cut/fill maps | between surfaces or against a design elevation; legend, tolerance |
| Comparison maps | surface ↔ surface with dz labels on a grid; cloud ↔ surface — per-point deviation, statistics and histogram |

### Point clouds
| Feature | Implementation |
|---|---|
| Creating a new group | from a lasso selection, clipping zone, filter, classes or as a copy; move or copy |
| Adding and removing | import, merge groups, delete groups |
| Cleaning and reduction | SOR (statistical outlier removal), isolated points; voxel thinning, every N-th point, random |
| Deleting points | lasso (Shift/Ctrl to add/subtract), inside/outside the zone, hidden by the filter, by class |
| Color mode and filtering | RGB, elevation, intensity, classification, return number, per group, deviation; filtering by class, elevation, intensity, first returns only (on the GPU) |
| Clipping plane, section, limit box | box (with inversion), plane along an axis or the view direction, section of a given thickness with a view along its normal |
| Resetting and toggling clipping | toolbar buttons and the C / R keys |

### Formats
* **Import:** LAS 1.0–1.4 (point formats 0–10), **LAZ** (formats 0–3 and 6–8, own LASzip decoder),
  XYZ / CSV / TXT / PTS (auto-detection of the delimiter, decimal comma and column order, PNEZD/PENZD),
  PLY (ASCII/binary, points or mesh), OBJ, LandXML (TIN and CgPoints).
* **Export:** LAS 1.2, PLY, XYZ (clouds); LandXML, OBJ, PLY, DXF 3DFACE (surfaces); DXF (contours); CSV (volumes); PNG (screenshot).

World coordinates (e.g. UTM or local grids) are stored relative to the project origin, so float32 keeps millimetre precision.

## Running

### For end users — no .NET installation required
The application ships as a single self-contained file `TerraSurvey.exe` (about 45 MB): the .NET runtime and the web UI
are embedded, nothing needs to be installed on the target PC. Double-click it and the browser opens
(`http://127.0.0.1:5178/`; if the port is busy, a free one is chosen). To get started: File → Open demo project — a synthetic site with two surveys (~0.9 million points): a building, trees,
a stockpile of bulk material and noise; in the second survey part of the stockpile has been removed, a pit dug
and a mound placed.

Ready-made builds:
* **GitHub Actions** builds `win-x64` and `linux-x64` on every push to `main` (Actions tab → latest run → Artifacts);
  when a `v*` tag is pushed (for example `git tag v1.0.0 && git push --tags`), the archives are published to Releases.
* **Locally:** `publish.cmd` (Windows) or `./publish.sh` → `publish/win-x64/TerraSurvey.exe`.

Options: `--port 5200`, `--no-browser`, `--webroot <folder>` (serve the UI from a folder — for UI development).

### For development
Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet run --project src/TerraSurvey.App -c Release      # or run.cmd / run.sh
dotnet run --project src/TerraSurvey.App -- --webroot src/TerraSurvey.App/wwwroot   # edit the UI without rebuilding
```

## Architecture

```
src/TerraSurvey.Core    dependency-free core: geometry, Delaunay, TIN, rasters, ground filter,
                        contours, volumes, comparison, point clouds (SoA), spatial indexes,
                        IO (LAS/LAZ/XYZ/PLY/OBJ/LandXML/DXF)
src/TerraSurvey.App     Kestrel host + REST/binary API + wwwroot (Three.js, ES modules, no bundler),
                        embedded into the assembly as resources → one self-contained exe
tests/TerraSurvey.Tests console test suite (no NuGet): accuracy of Delaunay, volumes, contours, IO, LAZ, filters
```

* Point clouds are sent to the browser as binary buffers (float32 XYZ, uint8 RGB, uint16 intensity, classes)
  and drawn by a shader that applies color modes, filters and clipping without re-sending data.
* Point operations (lasso selection, deletion, groups) run on the server using the camera matrix and
  the same clipping and filter settings as on screen.
* A surface stores its **definition** (members, parameters, list of edits) and is rebuilt when its members or
  source clouds change — as in engineering packages.
* The core does not depend on the UI: it can be used from an Avalonia/WPF application unchanged.
* Localization is gettext-style: the Russian source text is the key and `wwwroot/i18n/en.json` holds the translations;
  keys with `{0}` placeholders also work as patterns. The same dictionary is used by the browser UI and the server
  (error messages, generated names). Adding a language means adding one JSON file and an entry in `LANGS` (`js/i18n.js`).

## Tests

```bash
dotnet run --project tests/TerraSurvey.Tests -c Release
```

Covered: the Delaunay empty-circle property, volumes (exact integration, a cone vs. πr²h/3, shifted surfaces),
contours, cut-out/fill, LAS/PLY/OBJ/LandXML/CSV, LAZ (byte-for-byte match with LAS for formats 1/3/6/8,
files produced with laspy + lazrs), the ground filter and SOR on the demo data, stockpile and epoch-to-epoch
volumes against analytic values.

## MVP limitations

* Breaklines are inserted into the TIN as densified points (no hard edge constraints).
* Point clouds are loaded fully into memory (comfortable up to ~20–30 million points); hundreds of millions would need an octree/LOD.
* LAZ: waveform data and legacy v1 items are not supported.
* There is no native project file — data is exported to standard formats.

## License

TerraSurvey is released under the [MIT License](LICENSE).
Third-party components and their licenses are listed in [NOTICE.md](NOTICE.md).
