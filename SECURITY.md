# Seguridad / Security

## Español

Se corrige sólo la última versión publicada. Para informar una vulnerabilidad, usá **Security → Report a vulnerability** en el repositorio; no abras un issue público ni adjuntes catálogos o documentos reales.

A tener en cuenta:

- `catalog.db` contiene rutas y el texto de tus EPUB y PDF, sin cifrar.
- Itarsh procesa archivos EPUB y PDF de las carpetas agregadas. Un archivo malicioso puede afectar al extractor; los límites de tamaño y tiempo reducen el riesgo pero no lo eliminan.
- «Abrir» ejecuta el archivo con la asociación de Windows, igual que un doble clic en el Explorador.
- Los binarios no están firmados. Verificá el SHA-256 publicado.

## English

Only the latest release receives fixes. To report a vulnerability, use **Security → Report a vulnerability** on the repository; please do not open a public issue or attach real catalogs or documents.

Keep in mind:

- `catalog.db` holds file paths and the text of your EPUB and PDF files, unencrypted.
- Itarsh parses EPUB and PDF files from the folders you add. A malicious file may affect the extractor; size and time limits reduce but do not remove the risk.
- “Open” launches the file through its Windows association, like a double click in Explorer.
- Binaries are not code-signed. Verify the published SHA-256.
