# Third-party components

## MorphoHDL

Files under `vendor/` and `graphs_engine/` are taken unmodified from MorphoHDL:

- <https://github.com/paradigms-of-intelligence/morpho>
- Copyright 2026 Google LLC
- Licensed under the Apache License, Version 2.0 (see `vendor/LICENSE`)

Vendored files:

| File | Origin |
|---|---|
| `vendor/force_layout.js` | `js/force_layout.js` |
| `vendor/utils.js` | `js/utils.js` |
| `graphs_engine/main.wasm` | `graphs_engine/main.wasm` |

`graphs_engine/main.wasm` sits at the site root because `force_layout.js` fetches
it by the relative path `graphs_engine/main.wasm`.

Lab Manager uses morpho's `LayoutEngine` — a Barnes-Hut multibody simulation
compiled to WebAssembly — to lay out the lab topology graph. `lab-renderer.js`
and `index.html` are Lab Manager's own code and are not part of MorphoHDL.

### Why a circuit layout engine fits a lab topology

morpho models circuits, not general graphs, so it reads cells, pins and nets. The
mapping is close to literal here:

| morpho | Lab Manager |
|---|---|
| cell | a lab, virtual machine or virtual switch |
| net | a connection; a virtual switch genuinely is a shared medium |
| pin | a machine's attachment to that medium, i.e. a vNIC |
| parent | lab membership, which also seeds a machine's start position beside its lab |

morpho derives one link per `(net.driverCell, pin.cell)` pair, so every edge in
the lab graph becomes a net driven by its source with a single pin on its target.
`MorphoGraphAdapter` in `LabManager.Core` performs that mapping and is unit
tested against morpho's own link-derivation logic.

## Re-vendoring and verification

The upstream clone is not committed. To restore it:

```
git clone --depth 1 https://github.com/paradigms-of-intelligence/morpho.git third_party/morpho
```

Then copy `js/utils.js` and `js/force_layout.js` into `vendor/`,
`graphs_engine/main.wasm` into `graphs_engine/`, and `LICENSE` into `vendor/`.

To check the mapping against the real engine, export this host's graph and run it
through morpho under Node:

```
$env:LABMANAGER_LIVE_TESTS = '1'
$env:LABMANAGER_MORPHO_EXPORT = 'C:\temp\graph.json'
dotnet test tests\LabManager.HyperV.Tests --filter ExportRealHostGraphForMorpho

cd src\LabManager.App\Assets\morpho
node ..\..\..\..\tools\verify-morpho-layout.mjs C:\temp\graph.json
```

The exported graph contains real machine names and addresses, so it is written
outside the repository and is not committed.

To exercise the pointer behaviour, serve this folder (`python -m http.server`),
open it, then call `window.setLabGraph(graph)` and inspect the read-only
`window.labGraphInspect`.
