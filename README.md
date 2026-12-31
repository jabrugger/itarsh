# Itarsh

Catálogo local para encontrar y consultar cualquier archivo de una colección, sin importar su origen o ubicación.

Prioridades: búsquedas rápidas, bajo consumo de recursos y vista previa integrada.

TeleVault descarga. NomiFix organiza. Itarsh encuentra.

## Estado

Primera versión con correcciones de identidad y uso: el catálogo distingue archivos iguales salvo acentos, recupera archivos que reaparecen, no inventa renombrados por tamaño y fecha, permite recorrer todos los resultados y busca en todas las carpetas por defecto.

Esta iteración suma identidad de archivo de 128 bits en NTFS/ReFS, catalogación de archivos de OneDrive a petición, escaneo por lotes con identidad en la misma pasada, consultas mixtas con FTS y paginación por cursor. El esquema base es ahora una versión 2 compacta con IDs binarios, fechas en ticks UTC y FTS con contenido externo. También se completa la interfaz básica: quitar raíces, cancelar escaneos, exclusiones por raíz y resaltado de coincidencias. La suite tiene 177 pruebas.

## Requisitos

- Windows 10 o posterior.
- SDK de .NET 10.

## Compilar, probar y ejecutar

```powershell
dotnet build Itarsh.slnx
dotnet test Itarsh.slnx
dotnet run --project src/Itarsh.Desktop
```

La base se crea en `%LOCALAPPDATA%\Itarsh\catalog.db`. Para empezar de cero, cerrá la aplicación y eliminá esa carpeta.

Para pruebas manuales aisladas se puede indicar otra base con la variable `ITARSH_CATALOG_PATH`. Así se evita tocar el catálogo personal:

```powershell
$env:ITARSH_CATALOG_PATH = "$env:TEMP\itarsh-prueba\catalog.db"
dotnet run --project src/Itarsh.Desktop
```

## Estructura

| Proyecto | Responsabilidad |
| --- | --- |
| `src/Itarsh.Core` | Modelo, contratos y casos de uso. Planificador de escaneos, sin dependencias de SQLite ni de WPF. |
| `src/Itarsh.Infrastructure` | SQLite y FTS5, migraciones, enumeración del sistema de archivos, identidad nativa de Windows y consultas. |
| `src/Itarsh.Desktop` | Aplicación WPF con MVVM: búsqueda, filtros, paginación, resultados virtualizados y acciones sobre archivos. |
| `src/Itarsh.Worker` | Cola persistente, extracción EPUB/PDF y publicación transaccional de contenido. |
| `tools/Itarsh.Bench` | Banco de pruebas de catálogo, consultas y paginación, con base temporal aislada. |
| `tests/Itarsh.Tests` | Pruebas del planificador, del catálogo, de la búsqueda, del esquema, del Worker y de la interfaz (view model). |

`src/Itarsh.Worker` hospeda la cola persistente y el procesamiento en segundo plano dentro de Desktop.

## Qué hace hoy

- Agrega una o varias carpetas como raíces del catálogo, sin mover ni copiar archivos.
- Quita una raíz del catálogo con confirmación. Borra sus registros, nunca los archivos del disco.
- Escanea en segundo plano y guarda nombre, ruta relativa, extensión, tamaño y fechas.
- Permite cancelar un escaneo en curso: los lotes ya confirmados quedan en el catálogo y no se confirman ausencias.
- Guarda exclusiones por raíz (subcarpetas que no se recorren) y las aplica en el próximo escaneo.
- Confirma el catálogo por lotes de 500 archivos: lo ya confirmado se puede buscar mientras el escaneo continúa.
- Reescanea de forma incremental: sólo escribe archivos nuevos, modificados o con la ruta corregida.
- Cataloga los archivos de OneDrive a petición: sólo se omiten enlaces simbólicos, uniones y puntos de montaje, no cualquier punto de reanálisis.
- Confirma ausencias únicamente cuando el recorrido terminó completo y sin errores de acceso.
- Restaura el registro cuando un archivo ausente reaparece en la misma ruta, aunque el tamaño y la fecha coincidan: conserva el ID, vuelve a estado presente sin incrementar `content_version`.
- Corrige la ruta guardada cuando el nombre real del disco cambia sólo de mayúsculas o de acentos.
- Marca una raíz como no disponible si la carpeta o la unidad desaparecen, sin dar de baja sus archivos.
- Busca por fragmentos de nombre o ruta, sin distinguir mayúsculas ni acentos (`añoranza` = `anoranza`), con filtros por carpeta, tipo y fecha de modificación.
- Resalta en la columna Nombre el fragmento que coincide con la búsqueda, usando `HighlightBrush` del tema y sin desactivar la virtualización.
- Busca en todas las carpetas por defecto y permite filtrar por una raíz concreta.
- Mantiene separado el filtro de resultados del selector de la carpeta que se va a escanear.
- Prioriza coincidencias en el nombre sobre coincidencias en la ruta y ordena de forma estable.
- Cancela la búsqueda anterior mientras se escribe, reinicia la paginación al cambiar la consulta y descarta páginas de consultas viejas.
- Muestra los resultados de a 200 con `Cargar más resultados`, sin contar el total del catálogo. La grilla sigue virtualizada.
- Abre el archivo o lo muestra en el Explorador.

### Identidad de rutas y búsqueda

La búsqueda y la identidad usan dos representaciones distintas:

- `name_folded` y `relative_path_folded` quitan acentos y se usan sólo para buscar. Por eso `ano.pdf` y `año.pdf` aparecen con cualquiera de las dos grafías.
- `relative_path_key` conserva los acentos y no distingue mayúsculas. Se usa para reconocer el mismo archivo y para el índice único por raíz. `ano.pdf` y `año.pdf` son dos registros distintos.

Las raíces usan la misma separación (`path_key`). Dos carpetas que sólo difieren por acentos no se confunden.

La base nueva se crea como **versión 2 compacta**: `id` y `root_id` son BLOB de 16 bytes, las fechas son ticks UTC en `INTEGER`, y el FTS usa contenido externo (`content = 'files'`) con triggers que usan el comando `'delete'` para actualizar el índice. `files.seq` es `INTEGER PRIMARY KEY` y `id` es BLOB único; el índice apunta a `content_rowid = 'seq'`, así un `VACUUM`, un volcado o una restauración no pueden desalinear el FTS de los archivos. Se conserva `relative_path_key` para la identidad de ruta; no se depende de una collation personalizada. Una base creada por las versiones previas de esta etapa no se migra: se rechaza con un mensaje para eliminarla, ya que no existían catálogos reales.

### Renombrados y movimientos

No se infiere un renombrado a partir de tamaño y fecha: esa combinación no demuestra que sea el mismo archivo.

Un archivo que cambia de ubicación conserva su ID sólo si la identidad nativa de archivo y volumen lo confirma y esa identidad corresponde a un único registro candidato. Antes de aceptarlo, se comprueba que la ruta anterior del candidato ya no exista en disco: así un enlace duro no hereda el registro ni las etiquetas de otro archivo. Si hay ambigüedad o no hay evidencia, se registra un archivo nuevo y se confirma la ausencia anterior sólo cuando el recorrido fue completo.

La identidad se captura con `GetFileInformationByHandleEx(FileIdInfo)` (128 bits) durante la misma pasada de enumeración, sólo para archivos nuevos, ausentes que reaparecen o registros sin identidad:

- Se usa en volúmenes locales NTFS o ReFS. En ReFS el identificador de 64 bits de la API anterior no era confiable; `FILE_ID_INFO` devuelve 128 bits y se conserva entre renombrados.
- Se omite en unidades de red, FAT/exFAT y carpetas UNC. En esos casos un movimiento se trata como baja más alta, sin fusionar registros.
- Abre un identificador por archivo la primera vez que se cataloga o cuando falta la identidad; no vuelve a abrirlos en escaneos posteriores. No se recalculan hashes ni se recorre toda la biblioteca para identificarla.
- Los enlaces duros comparten identidad; si hay más de un registro candidato, no se fusiona ninguno.
- El identificador de 128 bits reduce el riesgo de reutilización frente al valor de 64 bits de la API anterior, aunque no es una garantía absoluta.

### Búsqueda e índice

SQLite usa FTS5 con tokenizador `trigram` definido en `Migrations/001_core.sql`, con contenido externo. El proveedor SQLite incluido lo soporta; si faltara, la creación del esquema falla en lugar de iniciar sin índice. El código de búsqueda conserva una salida por `LIKE` para bases donde el índice no esté disponible.

Los términos de tres letras o más se resuelven con FTS. Los de una o dos letras no pueden resolverse con trigram y se aplican como `LIKE` **sobre las filas que ya filtró FTS** cuando la consulta combina términos largos y cortos. Una consulta compuesta únicamente por términos de una o dos letras todavía recorre la tabla; es el único caso que queda fuera del índice y el banco de pruebas lo mide aparte.

La primera página no calcula totales: pide 201 filas, muestra 200 y usa la fila extra sólo para saber si hay más. La continuación usa un cursor (coincidencia de nombre, nombre plegado e ID), no `OFFSET`: si se agregan archivos mientras se pagina, no se repiten ni se saltean los resultados ya vistos. El orden es determinista por coincidencia de nombre, nombre plegado e ID.

### Escritura y recuperación

Cada lote de 500 archivos se confirma en su propia transacción; el cierre del escaneo marca ausencias y actualiza la raíz en otra transacción. Las lecturas usan conexiones separadas y WAL, así que ven los lotes ya confirmados. Si se cancela o falla un lote, lo anterior queda catalogado y el próximo escaneo reconcilia. Antes de aplicar migraciones pendientes se crea una copia coherente con la API de backup de SQLite.

## Banco de pruebas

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

### Colección real

Medición sobre `c:\temp\test_catalogo` (100 PDF, 142,7 MB), con 20 repeticiones por consulta:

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

### Banco de contenido EPUB y PDF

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

## Worker y búsqueda por contenido

`Itarsh.Worker` es una biblioteca hospedada dentro de Desktop: no hay un proceso separado en esta versión. La cola vive en la misma base SQLite y es la fuente de verdad; el Worker sólo coordina el procesamiento en segundo plano con concurrencia inicial **1**.

**Flujo**

1. El escaneo confirma archivos nuevos o modificados y encola sólo `.epub` y `.pdf`.
2. El Worker toma un trabajo, extrae fuera de la transacción de escritura, comprime Brotli q5, verifica el texto comprimido sin materializar una segunda copia y confirma texto, índice, versión y estado en una transacción corta.
3. La búsqueda por nombres/rutas sigue usando el índice trigram actual. La búsqueda por contenido usa FTS5 por palabras con posiciones, una vista externa y `itarsh_inflate_brotli`.
4. La primera página de contenido se muestra sin fragmentos; los fragmentos se cargan después, sólo para esa página.

**Cola persistente**

Estados: `pending`, `processing`, `completed`, `failed`. La clave es `(file_id, content_version, extractor_version)`. Al iniciar, los trabajos `processing` vuelven a `pending` y recuperan el intento consumido. Una interrupción voluntaria también devuelve el trabajo a `pending` sin gastar reintentos. Los errores transitorios se reintentan con backoff hasta tres intentos; los archivos inválidos, sin texto, limitados o cifrados quedan terminales y no se reintentan indefinidamente. Antes y después de extraer se comparan tamaño y fecha del archivo. Un archivo cambiado descarta el resultado y queda pendiente de un nuevo escaneo. Un archivo temporalmente inaccesible (disco desconectado, archivo bloqueado o ruta que dejó de existir) vuelve a `pending` sin consumir reintentos y se reintenta tras una espera; si reaparece sin cambios, se indexa sin reescanear. Los errores al consultar la cola se reintentan con una demora y se muestran en el estado de indexación. `content_queue` y `file_content` se eliminan en cascada al quitar una raíz. Los archivos ausentes o excluidos no aparecen en resultados de contenido, pero conservan su texto si la raíz se desconecta.

**Medición por documento**

`ContentWorker` registra una `ContentWorkMeasurement` por trabajo con tiempos de extracción, compresión, verificación y publicación, y muestras de working set, memoria privada, heap administrado y bytes asignados antes de cada etapa. `RecentMeasurements` conserva las últimas 4.096 mediciones; no se persisten. Los valores son lecturas del proceso completo, no de un documento aislado: sirven para ubicar el documento y la etapa que concentran el consumo, no como un pico exacto por archivo.

La verificación de compresión compara el Brotli descomprimido contra los bytes UTF-8 originales en bloques de 64 KiB. No crea una segunda copia completa del texto y mantiene la comprobación de integridad.

**Extracción de texto**

El EPUB se recorre con `XmlReader` en streaming: no se materializa un `XDocument` por capítulo. Las entradas se leen en un `MemoryStream` pre-dimensionado y se decodifican sin `ToArray()`. La normalización se hace en una sola pasada sobre el `StringBuilder`, sin cadenas intermedias por reemplazo. El fallback para HTML no XML conserva las mismas reglas de etiquetas y decodificación.

Medición aislada sobre los mismos 312 EPUB, sin búsquedas concurrentes:

| Métrica | Antes | Después |
| --- | ---: | ---: |
| Asignaciones | 5.226,9 MB | **2.581,5–2.581,9 MB** (−50,6%) |
| Tiempo de extracción | 5.873 ms | **2.927–3.001 ms** (−49% a −50%) |
| Pico WS por documento | 288,0 MB | **179,8–205,6 MB** (−29% a −38%) |
| Pico privado por documento | 257,8 MB | **149,1–174,8 MB** (−32% a −42%) |
| Texto | — | SHA-256 idéntico en los 312 |

El PDF sigue en `PdfPig` 0.1.16 (Apache-2.0). La atribución corregida separa la construcción de la página de la construcción de su texto. Sobre los mismos 28 PDF (6.103 páginas), en una corrida aislada:

| Etapa | Asignaciones | Tiempo |
| --- | ---: | ---: |
| Construcción de página (`GetPages`/`GetPage`) | 9.360,7 MB (97,2%) | 11.649 ms |
| Apertura del documento | 152,4 MB (1,6%) | — |
| Normalización | 49,2 MB (0,5%) | 52 ms |
| `page.Text` | 23,1 MB (0,2%) | 158 ms |
| Acumulación + resultado final | 46,3 MB (0,4%) | 15 ms |
| Cierre | ~0 | — |

`Page.Text` sólo concatena `Letters`; leer `Letters` directamente produce exactamente el mismo texto y las mismas asignaciones (23,1 MB). `ContentOrderTextExtractor` asigna 64,3 MB y coincide con el texto actual en 100 de 6.103 páginas. `GetWords` asigna 1.212,5 MB y coincide en 91 de 6.103. `ParsingOptions` no ofrece una opción pública para omitir rutas, imágenes o estructuras de página: `ClipPaths` ya está en `false` y `SkipMissingFonts` en `true`. Las asignaciones correlacionan 0,746 con caracteres/letras/operaciones, 0,058 con rutas y −0,159 con imágenes.

La atribución por hilo se validó contra el total del proceso: 9.644,4 MB frente a 9.646,8 MB (0,03% de diferencia). Las asignaciones son acumuladas, no memoria viva: el heap administrado vivo tuvo un pico de 105,0 MB (mediana 80,9 MB), por debajo del pico privado de 164,2 MB y del working set de 204,1 MB; no se interpreta esa diferencia como fuga ni como consumo nativo demostrado.

No se aplicó una optimización de producción: el 97,2% del costo está dentro de PdfPig y las alternativas públicas no reducen asignaciones sin cambiar el texto. Un experimento separado con otra biblioteca de extracción de texto requeriría comparar texto, offsets y licencia.

**Versionado**

`files.content_version` cambia cuando cambian tamaño o fecha. Un renombrado sin cambio de contenido conserva el texto y el índice. Un archivo modificado elimina inmediatamente el contenido anterior y encola la versión nueva; el Worker verifica de nuevo la versión y el estado de la cola antes de publicar. Un trabajo viejo que termina después de una actualización no publica nada. No se calculan hashes completos de la colección en cada escaneo.

**Base aislada**

La aplicación usa `%LOCALAPPDATA%\Itarsh\catalog.db` por defecto. Para pruebas y verificación visual se debe definir `ITARSH_CATALOG_PATH` a una base temporal; las preferencias se guardan junto a esa base. El esquema actual es la versión 2: las bases de desarrollo de la versión 1 no se migran y deben recrearse.

**Límites**

- Un documento lógico por archivo; el texto se guarda comprimido con Brotli q5.
- Sin OCR. PDF con columnas o texto superpuesto puede tener un orden de lectura imperfecto.
- Los fragmentos usan `snippet()` nativo y fallback propio por documento; una frase puede necesitar el fallback.
- El Worker no procesa una cola infinita en memoria: reclama un trabajo por vez y mantiene lotes y cachés acotados.
- La búsqueda por contenido no mezcla ranking con nombres/rutas: el alcance se elige explícitamente.
- La cola y el contenido se reconstruyen desde los originales; el índice FTS se puede reconstruir desde el texto comprimido.

**Verificación**

```powershell
$env:ITARSH_CATALOG_PATH = "C:\temp\itarsh-prueba\catalog.db"
dotnet run --project src/Itarsh.Desktop
```

Para una comprobación automatizada: `dotnet test Itarsh.slnx`.

## Limitaciones conocidas

- La extracción de contenido corre en el proceso de Desktop; todavía no hay un servicio independiente ni `FileSystemWatcher`.
- El banco no implementa capítulos o bloques como unidad FTS; sólo mide compresión por bloques y el costo de localizar el bloque. Tampoco implementa OCR, detección de columnas ni corrección de orden de lectura en PDF.
- No hay vista previa ni miniaturas.
- No hay integración con NomiFix ni con TeleVault.
- El escaneo se inicia manualmente; `FileSystemWatcher` todavía no programa trabajos.
- En volúmenes sin identidad nativa fiable, mover o renombrar un archivo lo trata como baja más alta.
- Los cambios de contenido se detectan por tamaño y fecha; no se calculan hashes de la colección.
- Una búsqueda compuesta sólo por términos de una o dos letras todavía recorre la tabla.
- La base ocupa alrededor de 630 bytes por archivo con 100 000 archivos sintéticos; la colección real medida tiene 100 PDF y 0,2 MB de catálogo.
- Las mediciones cubren 100 000 archivos sintéticos y una colección real de 100 archivos; falta comparar con Firebird.

## Próximos pasos

1. Convertir el Worker hospedado en un servicio independiente si la carga o el control de recursos lo requieren.
2. Pulir la búsqueda por contenido: filtros adicionales y más cobertura de frases nativas.
3. Vista previa bajo demanda con WebView2.
4. Reconciliación al iniciar, `FileSystemWatcher` agrupado y raíces de red.
5. Contratos versionados con NomiFix y observación de salidas de TeleVault.
6. Comparar SQLite con Firebird usando el banco y una colección grande.

## Licencia

[MIT](LICENSE) © 2026 Jorge Andrés Brugger. Los componentes de terceros conservan sus propias licencias.

## El nombre

Itarsh significa «encontrar» en tehuelche. El nombre vincula el proyecto con la Patagonia y con su propósito: encontrar y consultar los archivos de una colección, cualquiera sea su origen o ubicación.
