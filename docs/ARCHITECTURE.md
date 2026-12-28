# Architecture

OpenGPR is a small .NET 10 solution split into three projects:

```
src/OpenGPR.Core     recovery engine, container/log parsers, hashing, CSV export (no UI dependencies)
src/OpenGPR.App      WinForms desktop application (main window, logs, chip allocation)
tests/OpenGPR.Tests  console test harness (self-contained tests + optional fixture acceptance tests)
```

## Recovery pipeline

```
raw image (.img / .001)
        |
        v
[1] Scan (OpenGPR.Core.Scanner, MarkerParser, AtomParser)
        |  cluster grid, NAL / GoPro GP / MPEG / JPEG markers,
        |  ftyp / moov / mdat / JPEG / WAV atoms, cluster map
        |  optional raw copy of the first < 2 GiB: 2gb_image_yyyyMMdd.img
        v
[3] Create basic file (Reconstructor)
        |  walk MP4 boxes: ftyp -> [uuid/free] -> mdat -> moov
        |  match the moov atom, copy ftyp + moov clusters, parse the sample table
        v
[4/5] Rebuild chunks (Reconstructor, CandidateSearch)
        |  per video chunk: locate a matching marker on disk, copy clusters,
        |  skip used / JPEG / exFAT-dir / zero / ftyp blocks,
        |  hash every written cluster (MD5), track the fragment map
        v
Verify (Verify)
        |  structural check of sample offsets (GP headers / NAL lengths)
        v
output file + binary job log + trace (+ CSV export)
```

Files are written to the selected output folder as `recover_N.360`, `recover_N.mp4` or `.lrv`,
following the same naming and log-numbering rules as the classic tool. The MD5 stored in a job record
covers the write stream of stage 5 (including rewrites), matching the original behaviour; it is not
an integrity hash of the delivered file.

## Key types (`OpenGPR.Core`)

| Type | Role |
|---|---|
| `RecoveryEngine` (`RecoveryEngineImpl`) | entry point: scan + orchestrate recovery, progress and cancellation |
| `Scanner`, `MarkerParser`, `AtomParser` | stage 1: grid, markers, atoms, `2gb_image_*` copy, counters |
| `Moov`, `Reconstructor`, `CandidateSearch` | stages 3 and 5 for the GoPro Max / Hero path |
| `HashedFile`, `OutputFile`, `FileMap` | write stream, MD5, output file and fragment map |
| `Verify` (inside `Reconstructor`) | structural sample verification |
| `LogStore` (`LogStoreImpl`, `LogRecord`) | binary job log, trace rotation, CSV export |
| `JobOptions`, `JobProgress`, `JobResult`, `RecoveredFileInfo` | public API used by the UI |

## Data locations

- Job logs, traces and CSV exports: `%LOCALAPPDATA%\OpenGPR\gpr_data\{log,temp,export}` by default.
  Override with the `OPENGPR_DATA` environment variable.
- Recovered files and `2gb_image_*.img`: the folder chosen in the UI or passed with `-O`.
- No registry keys, machine identifiers, license files or activation data are created or required.

## Supported scope

- GoPro Max / Hero 4..11 and DJI AVC through the shared recovery routine.
- Raw sector images with 512-byte sectors (no physical-drive access, no E01/AFF).
- Camera profiles outside this scope are reported as unsupported.

See `README.md` for known limitations and verification results.
