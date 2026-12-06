# Third-party notices

TerraSurvey itself is licensed under the MIT License (see `LICENSE`). It includes or is derived from
the following third-party work, which remains under its own license.

## three.js
`src/TerraSurvey.App/wwwroot/vendor/three/` — three.js r187 (three.module.js, three.core.js, OrbitControls.js).
Copyright © 2010–2025 three.js authors. MIT License — see `vendor/three/LICENSE`.

## LASzip format / laz-rs
`src/TerraSurvey.Core/IO/LazDecoder.cs` is an independent C# implementation of the LASzip compressed
LAS format (format by Martin Isenburg, rapidlasso GmbH). The implementation was cross-checked against
the laz-rs crate (https://github.com/laz-rs/laz-rs), Copyright © Thomas Montaigu,
licensed under the Apache License, Version 2.0 (http://www.apache.org/licenses/LICENSE-2.0);
the context lookup tables for point formats 6–10 follow that implementation.

## Delaunator
`src/TerraSurvey.Core/Surfaces/Delaunay.cs` follows the sweep-hull algorithm of Delaunator
by Vladimir Agafonkin / Mapbox (ISC License, https://github.com/mapbox/delaunator).

## Test data
`tests/TerraSurvey.Tests/data/*.las|laz` are synthetic files generated with laspy and lazrs.
