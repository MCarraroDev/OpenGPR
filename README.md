# OpenGPR

**Open-source Windows recovery tool for GoPro Max / Hero camera images, written in C# and WinForms.**

[![CI](https://img.shields.io/github/actions/workflow/status/MCarraroDev/OpenGPR/ci.yml?branch=main&label=CI&logo=github)](https://github.com/MCarraroDev/OpenGPR/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/github/license/MCarraroDev/OpenGPR?color=blue)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6?logo=windows&logoColor=white)](#requirements)
[![UI](https://img.shields.io/badge/UI-WinForms-6f42c1)](#screenshots)
[![Last commit](https://img.shields.io/github/last-commit/MCarraroDev/OpenGPR)](https://github.com/MCarraroDev/OpenGPR/commits/main)
[![Status](https://img.shields.io/badge/status-active-brightgreen)](#project-status)

OpenGPR reconstructs fragmented GoPro Max / Hero video files (`.360`, `.mp4`, `.lrv`) from raw storage
images. It scans the image for MP4 atoms and video markers, parses the `moov` sample table, and rebuilds
each video chunk from matching clusters on disk. It is a native .NET 10 reimplementation of the classic
gpr64 recovery workflow, with a familiar desktop UI and a scriptable CLI.

**No license keys. No activation. No machine ID. No telemetry. No network calls.** Everything runs locally
on your image files.

## Screenshots

| Main window | Job logs |
|---|---|
| ![Main window](docs/screenshots/main.png) | ![Logs](docs/screenshots/logs.png) |

## Features

- **GoPro Max / Hero recovery path** — `ftyp`/`moov` extraction, sample-table driven chunk reconstruction,
  candidate marker search, fragment maps.
- **Raw image sources** — `.img`, `.001` and any raw sector image with 512-byte sectors.
- **Practical controls** — automatic or manual cluster size / cluster start, camera type, chip capacity,
  read-start offset and stop-on-blank.
- **Transparent results** — structural sample verification, per-file fragment map, MD5 of the write
  stream, binary job log and rotating trace files.
- **Job logs viewer** — browse previous jobs, inspect file records and export CSV (`Hex` toggle).
- **Cluster allocation view** — visual map of how clusters were classified during the scan.
- **Scriptable** — `OpenGPR.App.exe -I <image> -O <folder>` runs a recovery and exits.
- **No admin required** for image files, and no external dependencies beyond .NET 10.

## Requirements

- Windows 10 or Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download) (to build) or the published app (to run)

## Quick start

```powershell
git clone https://github.com/MCarraroDev/OpenGPR.git
cd OpenGPR
dotnet build src/OpenGPR.App/OpenGPR.App.csproj -c Release
.\src\OpenGPR.App\bin\Release\net10.0-windows\OpenGPR.App.exe
```

CLI mode:

```powershell
OpenGPR.App.exe -I "D:\images\card.img" -O "D:\recovered"
```

Or from source:

```powershell
dotnet run --project src/OpenGPR.App -- -I "D:\images\card.img" -O "D:\recovered"
```

### Using the app

1. Choose **`1: - Image file`** and browse to your raw image.
2. Pick an output folder.
3. Leave **Camera type** on `Auto` / `GoPro Max`, cluster settings on `Auto` unless you know the real
   cluster size, and click **`<< Recover all files >>`**.
4. Watch status, counters and elements in the **Recovery progress and status** panel.
5. Open **Logs..** to inspect the job, individual files and fragment records, or export CSV.

## How it works

```
raw image
   │
   ├─ 1. Scan       cluster grid, NAL / GoPro GP / MPEG / JPEG markers, MP4 atoms, cluster map
   │                 optional raw copy of the first < 2 GiB: 2gb_image_yyyyMMdd.img
   │
   ├─ 3. Basic file locate ftyp → mdat → moov, copy the matching moov clusters, parse sample table
   │
   ├─ 5. Rebuild    for each video chunk: find matching marker on disk, copy clusters,
   │                 skip used/JPEG/exFAT-dir/zero/ftyp blocks, hash every cluster written
   │
   ├─ Verify        structural check of sample offsets (GoPro GP headers / NAL lengths)
   │
   └─ Output        recover_N.360 / .mp4 / .lrv + binary job log + trace (+ CSV export)
```

- **Supported profiles**: GoPro Max, Hero 4–11, DJI AVC (shared recovery routine).
- **Cluster grid**: automatic detection defaults to 64 sectors (32 KiB) on raw images without a boot
  sector; manual cluster sizes up to 256 sectors are available. A numeric image extension
  (`.10 .20 .40 .80 .100 .200 .400`) selects 16–1024 sectors.
- **Log format**: compatible with classic gpr64 job logs (`0x738` header + `0x9428` records); see
  [docs/LOG_FORMAT.md](docs/LOG_FORMAT.md).
- **Architecture**: see [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Verification

The engine is validated against a private acceptance corpus captured during reverse-engineering: seven
fragmented-layout images plus two manual-cluster repeats, compared byte-for-byte with known originals and
with the original gpr64 job logs.

| Check | Result |
|---|---|
| Acceptance cases (tests 1–7, 3_2, 4_2) | **9 / 9 PASS** |
| Recovered file sizes and expected error blocks | exact |
| MD5 IDs in job records (`record+0x1E0`) | **11 / 11** match original logs |
| Log record fields (name, size, fragments, start sector, status, verify, resolution, frame, map) | match |
| CSV export vs. 8 real reference exports (528 rows) | identical, row for row |
| Private fixture suite (self-contained + fixture unit + acceptance) | **18 / 18 PASS** |

The private camera footage and reference logs are **not** included in this repository. On CI, the
self-contained tests run (`4 PASS`, fixture tests reported as `SKIP`, exit code 0). If you have your own
fixture folder laid out as `immagini_test/` + `artefatti/`, point `OPENGPR_FIXTURES` at it to run the full
acceptance suite:

```powershell
$env:OPENGPR_FIXTURES = "C:\path\to\fixtures"
dotnet run --project tests/OpenGPR.Tests/OpenGPR.Tests.csproj
```

Regular tests:

```powershell
dotnet run --project tests/OpenGPR.Tests/OpenGPR.Tests.csproj
```

## Project structure

```
OpenGPR/
├─ src/
│  ├─ OpenGPR.Core/     recovery engine, MP4/moov parser, hashing, log/CSV (no UI dependencies)
│  └─ OpenGPR.App/      WinForms UI: main window, Logs, Chip allocation, Help
├─ tests/
│  └─ OpenGPR.Tests/    test harness (self-contained + optional fixture acceptance)
├─ docs/
│  ├─ ARCHITECTURE.md
│  ├─ LOG_FORMAT.md
│  └─ screenshots/
├─ .github/workflows/ci.yml
├─ OpenGPR.slnx
├─ LICENSE
└─ README.md
```

## Project status

OpenGPR 1.0.0 targets the GoPro Max / Hero recovery workflow. It is actively maintained; issues and
pull requests are welcome. See [Limitations](#limitations) before using it on irreplaceable data.

## Limitations

- **Supported cameras**: GoPro Max / Hero 4–11 and DJI AVC through the common recovery routine. Other
  camera profiles are reported as unsupported.
- **Raw images only**: 512-byte-sector image files; no physical-drive access, no E01/AFF/Ex01 support.
- **Not implemented**: stage-6 orphan/partial fragments, logical exFAT directory recovery, `moov` repair,
  video thumbnails, GPS/gyro export, `.hdr` templates, multi-segment raw images.
- **Behavioral quirks kept for compatibility**: the MD5 in a job record covers the write stream
  (including rewrites and a few extra look-ahead blocks), so it is **not** an integrity hash of the
  delivered file; `Verify=OK` is a structural check with a tolerance and does not prove a file is intact.
- **AAC markers without a length prefix** are not enumerated; this does not affect the GoPro test corpus.
- Re-running a job into the same output folder overwrites previous `recover_*` files.
- `2gb_image_*.img` is a raw copy of the first clusters read from the source and can contain sensitive
  data: treat it as evidence and delete it when not needed.

## Data and privacy

- By default OpenGPR stores logs, traces and CSV exports under
  `%LOCALAPPDATA%\OpenGPR\gpr_data`; set `OPENGPR_DATA` to relocate them.
- No machine identifiers, volume serials, license files, activation data or registry keys are used.
- No telemetry and no network requests are made by the application; the **Help** button simply opens
  this repository in your browser.
- Source images are opened read-only; output files are written only to the folder you choose.

## Contributing

1. Fork the repository and create a feature branch.
2. Keep changes focused; add or update tests under `tests/OpenGPR.Tests`.
3. Make sure `dotnet build src/OpenGPR.App/OpenGPR.App.csproj` and
   `dotnet run --project tests/OpenGPR.Tests/OpenGPR.Tests.csproj` succeed.
4. Open a pull request describing the change and the evidence you used.

Please do not include personal camera footage, customer images, registration codes or logs containing
personal paths in issues or pull requests.

## Legal and attribution

OpenGPR is an independent, open-source reimplementation written from behavioural and static analysis of
the classic gpr64 4.38 recovery workflow. It contains no original binaries, no original source code and
no license/activation code. It is **not affiliated with, endorsed by, or sponsored by** CnW Recovery,
Clever Files, GoPro or any other vendor. Product names are used only for identification and format
compatibility. You are responsible for ensuring you have the right to recover the data you process.

## License

[MIT](LICENSE) © OpenGPR contributors
