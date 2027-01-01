<p align="center">
  <img src="docs/img/icono.png" alt="Itarsh icon: a guanaco reading a book" width="128">
</p>

<h1 align="center">Itarsh</h1>

<p align="center">
  A local catalog to find your files by name, path or contents.<br>
  Windows · .NET 10 · SQLite · MIT License · <strong>Beta</strong>
</p>

<p align="center">
  <a href="README.md">Español</a> · <strong>English</strong> ·
  <a href="https://ideaworks.com.ar/software/itarsh/">Project page</a>
</p>

![Itarsh showing a sample library](docs/img/principal.png)

Itarsh walks the folders you choose and keeps an index on your computer. Files stay where they are: they are not moved, copied or modified. *Itarsh* means “to find” in the Tehuelche language. **The user interface is in Spanish.**

## Features

- **Catalogs any file type** from one or more folders: name, path, size and dates.
- **Searches name and path fragments**, ignoring case and accents, with type and folder filters.
- **Searches inside EPUB and PDF**: whole words (all must appear) or quoted phrases, showing the matching snippet.
- **Rescans incrementally** and keeps the record of renamed or moved files when NTFS or ReFS can confirm they are the same file.
- **Remembers disconnected drives**: the folder is marked unavailable and its records are kept.
- Per-folder exclusions, open file, show in folder, light and dark themes.

| Content search | Dark theme |
| --- | --- |
| ![Searching for “guanaco” inside books and documents](docs/img/contenido.png) | ![Name search with the dark theme](docs/img/noche.png) |

Screenshots use made-up files.

## Install

Requirements: 64-bit Windows 10 or later. The package bundles .NET; nothing else to install.

1. Download `Itarsh-<version>-win-x64.zip` from [Releases](https://github.com/jabrugger/itarsh/releases).
2. Optional: compare the hash with the published `.sha256` file (`Get-FileHash .\Itarsh-*.zip`).
3. Unzip anywhere and run `Itarsh.exe`.

The executable is **not code-signed**, so Windows SmartScreen may warn on first run. If you trust the source, choose “More info” → “Run anyway”.

To uninstall, delete the program folder and, to remove the catalog too, `%LOCALAPPDATA%\Itarsh`.

## Usage

| Button or control | What it does |
| --- | --- |
| **Agregar carpeta** | Adds a folder and catalogs it; you can search while it runs |
| **Nombres y rutas / Contenido** | Search by name and path, or by document text |
| Double click | Opens the file with its default application |
| **Escanear** | Updates the selected folder after changes on disk |
| Folder button | Manages excluded subfolders |
| Trash button | Removes the folder from the catalog; **files are not deleted** |

Text extraction from EPUB and PDF runs in the background. The status bar shows progress and lets you pause it.

## Your data

Itarsh opens no network connections and sends nothing. The catalog lives in `%LOCALAPPDATA%\Itarsh\catalog.db` and holds your file paths and the **text of your EPUB and PDF files**, compressed but **not encrypted**. Protect that file as you would the originals.

Set `ITARSH_CATALOG_PATH` to use a different catalog, for example when testing.

## Known limitations

- **PDF**: no OCR; scanned or encrypted PDFs are not content-indexed. If a PDF separates the words within a line by position only, without storing the space, they come out glued and a word search misses them. Reading order may be wrong with columns or tables.
- Contents are indexed for EPUB and PDF only (not DOCX, TXT or others).
- Scanning is manual: folders are not watched.
- No preview or thumbnails.
- On network, FAT or exFAT drives a moved file counts as one removal plus one addition.
- Changes are detected by size and date; no hashes are computed.
- As a Beta, a future version may require deleting the catalog and scanning again.
- Tested with synthetic catalogs of 100,000 files and small real collections, not with large real libraries.

## Build from source

With the [.NET 10 SDK](https://dotnet.microsoft.com/download) or later:

```powershell
dotnet build Itarsh.slnx
dotnet test Itarsh.slnx
dotnet run --project src/Itarsh.Desktop
```

To build the distribution ZIP:

```powershell
powershell -ExecutionPolicy Bypass -File tools/publicar.ps1
```

## Documentation

- [Architecture overview](docs/architecture.en.md) · [full version in Spanish](docs/arquitectura.md)
- [Benchmarks (Spanish)](docs/banco-de-pruebas.md)
- [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

## License

[MIT](LICENSE) © 2026 Jorge Andrés Brugger · ideaworks. [Third-party components](THIRD-PARTY-NOTICES.md) keep their own licenses.
