# Job log and CSV format

OpenGPR writes job logs compatible with the binary format used by classic gpr64 job files, so existing
logs can be opened in the built-in Logs window and exported to CSV.

## Binary log

One file per job in `gpr_data/log`: `yyyyMMdd_jobNNNN.log`. All values are little-endian.

### Header (0x738 bytes)

| Offset | Size | Meaning |
|---|---|---|
| 0x000 | u32 | header size (`0x738`) |
| 0x008 | u64 | job start, Windows FILETIME (local wall-clock value) |
| 0x010 | u64 | job end / last update, FILETIME |
| 0x124 | char[0x40] | camera profile name (e.g. `GoPro Max`) |
| 0x164 | char[] | source image path (ANSI, NUL-terminated) |
| 0x284 | u32 | filesystem: 1 = FAT32/other, 2 = exFAT |
| 0x2A0 | u64 | cluster start in sectors |
| 0x2E8 | u64 | cluster size in sectors |

### Record (0x9428 bytes per recovered file)

| Offset | Size | Meaning |
|---|---|---|
| 0x0000 | u32 | record size (`0x9428`) |
| 0x0008 | u32 | record index |
| 0x000C | char[0x144] | output path |
| 0x0150 | u64 | file size in bytes |
| 0x0160 | u64 | start sector |
| 0x0168 | u32 | status (1 = OK) |
| 0x0188 | char[16] | output extension |
| 0x01AC | u32 | fragment count (max 1536) |
| 0x01B4 | u32 | verification (0 = ?, 1 = OK, 2 = fail) |
| 0x01B8 | u64 | media creation time (FILETIME) |
| 0x01C0 | u64 | media modification time |
| 0x01C8 | u64 | third media date |
| 0x01D8 | u64 | time the record was added |
| 0x01E0 | byte[16] | MD5 of the stage-5 write stream |
| 0x01F8 | u64[1536] | fragment start sectors |
| 0x31F8 | u32[1536] | fragment lengths in sectors |
| 0x49F8 | u64[1536] | fragment start clusters |
| 0x79F8 | u32[1536] | fragment cluster counts |
| 0x9200 | u32 | low-resolution flag |
| 0x9204 | u32 | width, 16.16 fixed point |
| 0x9208 | u32 | height, 16.16 fixed point |
| 0x920C | u32 | frames / fps field shown as `Frame` |

## CSV export

`Export..` in the Logs window writes a CSV next to the selected path (or exports with the standard
`files_<job>.csv` default name in the export folder). Columns:

```
"index","status","size","full filename","filename","extension","verify",
"horizontal","vertical","frames","fragments","start sector","create date","modify date"
```

Numbers are hexadecimal by default (toggle `Hex`) and dates use `yyyy-MM-dd  HH:mm:ss`.
The optional API flag `CsvExportOptions.IncludeMd5Columns` appends `"MD5 hash"` and `"data_runs"`
pairs, with the same line-length cut-off as the classic exporter.

## Trace

`gpr_data/log/trace1.txt` .. `trace9.txt` rotate on each run. Each line is `HH:mm:ss - message`.
