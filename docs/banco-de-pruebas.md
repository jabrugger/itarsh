# Banco de pruebas y mediciones

[← README](../README.md)

`tools/Itarsh.Bench` mide la inserción por lotes, el tamaño de la base y del índice FTS, consultas p50/p95 y paginación por cursor. Por defecto usa una base temporal y no toca `%LOCALAPPDATA%`. Con `--scan` recorre una carpeta real en una base aislada y sólo lee sus metadatos.

```powershell
dotnet run -c Release --project tools/Itarsh.Bench -- --files 100000
dotnet run -c Release --project tools/Itarsh.Bench -- --scan "D:\Colección"
```

Opciones: `--db` para una base concreta, `--overwrite` para reemplazarla, `--runs` para repeticiones, `--keep` para conservar la temporal. `--help` muestra la lista completa.

Medición de referencia en esta máquina (Windows, NTFS, .NET 10, 100 000 archivos sintéticos con nombres y rutas cortas, 20 repeticiones por consulta):

| Métrica | Resultado |
| --- | --- |
| Inserción por lotes | 13,9 s |
| Base completa | 63,1 MB |
| Índice FTS trigram (aprox.) | 14,9 MB |
| Primera página sin texto, p95 | 1,0 ms |
| Fragmento de nombre, p95 | 79 ms |
| Fragmento de ruta, p95 | 22 ms |
| Consulta mixta larga + corta, p95 | 91 ms |
| Sólo término de 1-2 letras, p95 | 60 ms |
| Paginación por cursor | 0,5 ms por página |

La versión compacta redujo la base de 94,8 MB a 63,1 MB cada 100 000 archivos, manteniendo las latencias. Son mediciones preliminares, no una garantía: los nombres sintéticos son más uniformes que una colección real y el hardware de cada equipo cambia el resultado. El banco existe para comparar cambios y, más adelante, motores.

## Colección real

Medición sobre una colección local de 100 PDF (142,7 MB), con 20 repeticiones por consulta:

| Métrica | Resultado |
| --- | --- |
| Archivos | 100 PDF |
| Primer escaneo | 37 ms |
| Base | 0,2 MB |
| Índice FTS trigram (aprox.) | < 0,1 MB |
| Primera página sin texto, p95 | 0,4 ms |
| Nombre o título, p95 | 1,2 ms |
| Fragmento de nombre, p95 | 0,4 ms |
| Fragmento de ruta, p95 | 0,8 ms |
| Consulta mixta larga + corta, p95 | 0,3 ms |
| Sólo término de 1-2 letras, p95 | 0,3 ms |
| Paginación por cursor | 0,4 ms por página |

Es una colección chica: sirve para comprobar el comportamiento real de nombres, extensiones y escaneo, no para extrapolar el rendimiento a una biblioteca grande.

## Banco de contenido EPUB y PDF

El mismo ejecutable tiene un modo para analizar almacenamiento e indexación de contenido. Lee los originales sin modificarlos y crea bases nuevas en una carpeta de salida:

```powershell
dotnet run -c Release --project tools/Itarsh.Bench -- --content "RUTA" --sample 60 --seed 12345 --out "RUTA_SALIDA" --keep
```

La entrada puede contener EPUB y PDF. `--sample 0` procesa todo; `--seed` fija la muestra; `--keep` conserva la corrida. `--runs` y `--warmup` controlan las repeticiones; `--blocks` fija los tamaños de bloque; `--skip-concurrency` omite el escenario de recuperación; `--skip-compression` omite la matriz separada de compresión; `--only D2,D2B` construye sólo las bases indicadas. La ayuda completa está en `--help`. Para una muestra de dos carpetas se pueden usar uniones o enlaces del sistema de archivos en una carpeta temporal, sin copiar los originales.

**Extracción EPUB**

- Sigue el `manifest` y el `spine` del OPF en orden de lectura. Un recurso del spine se procesa una sola vez.
- Incluye `linear="no"` como contenido auxiliar; así se pueden encontrar notas, apéndices o respuestas. Se registran la cantidad de secciones auxiliares y sus bytes.
- La navegación declarada con `properties="nav"` y los recursos del manifest que no están en el spine quedan fuera: portada, audio, fuentes, imágenes y tablas de contenido.
- Ignora `script`, `style`, `head`, `svg` y `noscript`. Si un XHTML no es XML válido, usa un extractor de respaldo y lo informa.
- Los nombres internos del ZIP se comparan de forma sensible a mayúsculas, con `/` como separador y sin reglas de rutas de Windows. `..` se resuelve como URI, no con `Path.GetFullPath`.
- Las secciones se separan con un token improbable (`itarshsectionboundary`) para que FTS no invente frases entre secciones independientes. El token se descarta al construir fragmentos.
- Un EPUB válido sin texto (por ejemplo, sólo imágenes) queda como **sin texto**, no como fallo.

**Extracción PDF**

- Usa PdfPig 0.1.16 (Apache-2.0, motor administrado; https://github.com/UglyToad/PdfPig). No hay OCR ni dependencias nativas.
- Extrae texto por página, conserva la cantidad de páginas y un offset de texto por página en `pages.csv`. Ese offset no se indexa.
- Distingue procesado, sin texto, limitado, cifrado/no accesible y fallo real. El tiempo se controla entre páginas: PdfPig no permite interrumpir una página individual.
- No garantiza un orden de lectura correcto en PDF con columnas, tablas o texto superpuesto. Es una limitación del formato y del extractor.

**Bases comparadas**

| Base | Almacenamiento | Índice |
| --- | --- | --- |
| A | texto UTF-8 sin comprimir | ninguno |
| B | texto UTF-8 sin comprimir | FTS5 `unicode61` con contenido externo |
| C | sin texto | sólo FTS5 `unicode61` contentless |
| D1 | texto comprimido con zlib en `documents` | FTS5 `unicode61` contentless-delete |
| D2 | texto comprimido con zlib en `documents` | FTS5 `unicode61` external-content sobre una vista |
| D2B | texto comprimido con Brotli q5 en `documents` | FTS5 `unicode61` external-content sobre una vista |
| E | texto UTF-8 sin comprimir | FTS5 `trigram` con contenido externo |

B, C, D1, D2 y D2B usan `unicode61 remove_diacritics 2`, `detail=full` y `columnsize=1` para conservar posiciones de frase y el ranking BM25. E usa `trigram`: sus consultas son de subcadena y no son equivalentes a palabra o frase.

**D1** guarda el BLOB comprimido y un índice contentless-delete. Los fragmentos se construyen descomprimiendo sólo los resultados de la página. La reconstrucción del índice se hace con código propio: `delete-all` y reinserción desde el texto comprimido, sin volver a leer los originales. La tabla contentless no admite `rebuild` de FTS5. En todas las bases el índice se mantiene desde el código, no con triggers, para medir el costo real de cada operación.

**D2** registra una función escalar `itarsh_inflate` en cada conexión, expone `documents_text` como vista (`seq`, texto descomprimido) y declara esa vista como contenido externo de FTS5. **D2B** usa la misma estructura con `itarsh_inflate_brotli` y BLOBs Brotli q5. `snippet()` y `highlight()` leen la vista, por lo que descomprimen bajo demanda. Las funciones se registran también en conexiones reutilizadas del pool. La actualización se hace en una transacción: baja del índice con el texto viejo, cambio del BLOB, alta con el texto nuevo. `rebuild` de FTS5 funciona sobre la vista.

`highlight()` devuelve el texto completo con marcas; `snippet()` devuelve una ventana. El banco **prueba primero `snippet()` nativo para frases** y mide también la selección propia. Si la cobertura no es completa, usa la selección propia; la comparación queda en `phrases.csv`. Para varios términos se usa selección propia con ventana deslizante: los conteos se mantienen al avanzar y la tokenización se detiene cuando ya se encontró una ventana con todos los términos y su contexto.

**Consultas y fragmentos**

El contrato es acotado: palabra, varias palabras, frase, prefijo y subcadena. No es un parser de FTS5 ni de SQL. Los términos se generan desde el corpus, se pliegan y se citan; las consultas se verifican contra un comparador independiente que no reutiliza el generador de fragmentos.

Los fragmentos buscan palabras completas, no subcadenas dentro de otra palabra. Una frase debe aparecer como frase; varios términos pueden producir hasta dos ventanas acotadas. Los rangos se calculan sobre el texto original y se mantienen válidos con emojis y marcas combinadas. El texto no se interpreta como HTML: se muestra tal como se extrajo.

**Compresión y bloques**

Se comparan zlib y Brotli (calidades 5 y 9) sobre el documento completo y sobre bloques de 32 y 64 KiB. Los tamaños de bloque son bytes UTF-8 y los cortes se mueven al inicio de un carácter para no partir secuencias. La unidad de índice FTS sigue siendo un documento por libro: no se cambia a un documento por bloque. Brotli q11 se probó en una muestra exploratoria y se descartó por su costo de compresión. Además de la matriz, **D2B integra Brotli q5 en la vista** para medir tamaño, consultas y fragmentos con el códec real, no sólo la compresión aislada.

`blocks.csv` mide el mecanismo real de localización sin un índice por bloque: descomprimir bloques en orden y buscar el término hasta encontrarlo. Un término en el último bloque no ahorra trabajo frente a descomprimir todo. Indexar bloques cambiaría las frases que cruzan límites, el largo de documento y BM25; no se implementó como base.

**Concurrencia y recuperación**

El escenario usa una copia de cada base comprimida (D1, D2 y D2B). Busca en un hilo mientras inserta, actualiza y elimina lotes acotados, y luego cancela la búsqueda. Después lanza un proceso hijo que inserta documentos sintéticos y lo termina de forma abrupta; reabre la base con conexiones nuevas, comprueba `PRAGMA integrity_check`, busca coincidencias obsoletas, reconstruye el índice desde el texto comprimido y vuelve a comprobar. No toca procesos ni bases ajenas.

**Límites y recursos**

- 256 MB por EPUB, 512 MB por PDF, 32 MB por entrada descomprimida, 512 MB de descompresión acumulada, 64 MB de texto, 2.000 ítems de spine, 10.000 entradas ZIP, 5.000 páginas PDF y 60 s por archivo.
- Una extracción que alcanza un límite queda como **limitada**; no se inserta como si fuera completa.
- Las bases se miden después del checkpoint normal, después de `optimize` y después de `VACUUM`. WAL, SHM y journal se informan por separado. En D1/D2/D2B, el tiempo de construcción incluye la compresión; `CompressionTime` la separa.
- El espacio se informa en bytes exactos en los CSV y en KiB/MiB/GiB en la consola. La atribución por tabla usa `dbstat`; si no está disponible, se informa el tamaño lógico y se indica en `atribucion_paginas_exacta`.
- Memoria y CPU se muestrean cada 50 ms; el pico es observado, no absoluto. El pico de carpeta también es muestreado.
- El corpus extraído se escribe en una carpeta temporal `corpus/`, se procesa documento por documento y se elimina al terminar. Nunca se conserva todo el corpus descomprimido en memoria.

La corrida escribe `documents.csv`, `pages.csv`, `sizes.csv`, `bases.csv`, `compression.csv`, `blocks.csv`, `queries.csv`, `phrases.csv`, `snippets.csv`, `checks.csv`, `resources.csv` y `summary.md` en la carpeta de salida, que debe quedar fuera del repositorio o dentro de una carpeta ignorada. Los informes pueden contener rutas de la colección: no se publican. `resources.csv` separa extracción, construcción, mantenimiento y consultas; cada fase tiene su propio muestreo de working set, memoria privada, CPU y carpeta.

No se mide caché del sistema operativo realmente fría: abrir una conexión nueva no vacía la caché del sistema. Los tiempos corresponden a una máquina y un corpus concretos y no se extrapolan como garantía para colecciones mayores.
