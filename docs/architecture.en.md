# Architecture overview

[← README](../README.en.md) · [Full document in Spanish](arquitectura.md)

| Project | Responsibility |
| --- | --- |
| `src/Itarsh.Core` | Model, contracts, use cases and scan planner. No dependency on SQLite or WPF. |
| `src/Itarsh.Infrastructure` | SQLite and FTS5, schema, file enumeration, Windows file identity, text extraction and queries. |
| `src/Itarsh.Worker` | Persistent queue and background EPUB/PDF indexing, hosted inside the desktop process. |
| `src/Itarsh.Desktop` | WPF application (MVVM). |
| `tools/Itarsh.Bench` | Catalog and content benchmarks on isolated temporary databases. |
| `tests/Itarsh.Tests` | xUnit tests. |

- **Scanning** commits batches of 500 files. Missing files are only confirmed after a complete walk without access errors.
- **Identity**: paths are compared case-insensitively but accent-sensitively; search folds accents. Renames are never guessed from size and date, only confirmed through the 128-bit NTFS/ReFS file identity.
- **Name search** uses FTS5 with the `trigram` tokenizer. Queries made only of one- or two-letter terms scan the table.
- **Content search** uses FTS5 `unicode61` over Brotli-compressed text. Jobs are versioned, so stale extractions are never published.
- **Extraction limits**: 256 MB per EPUB, 512 MB per PDF, 64 MB of text, 5,000 PDF pages and 60 s per file.
- **Schema** version 2. There is no upgrade path from other versions yet.
