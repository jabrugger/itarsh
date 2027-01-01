# Arquitectura y comportamiento

[← README](../README.md) · [English summary](architecture.en.md)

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

## Comportamiento del catálogo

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

**Separación de líneas en PDF**

`page.Text` no agrega nada entre líneas, así que desde la versión 2 del extractor el texto se arma desde `page.Letters` y se inserta un salto cuando la línea base se corre más de 0,7 veces el tamaño de letra (los subíndices y superíndices se corren menos) o el texto vuelve atrás a la misma altura. No se infieren espacios dentro de una línea. Las mediciones de la tabla anterior son de la versión 1; la colección de 28 PDF no se volvió a medir. Comparación de las dos versiones, en la misma máquina y en Release:

| Corpus | Asignaciones totales | Etapa de texto | Tiempo total |
| --- | ---: | ---: | ---: |
| 38 PDF locales (108 páginas) | 371,2 → 371,3 MiB | 0,2 → 0,3 MiB; 12–19 → 17–29 ms | 1,7–2,0 → 1,8–1,9 s |
| Sintético denso (2.000 páginas, 7,2 M caracteres) | 3.075,4 → 3.076,4 MiB | 13,7 → 13,9 MiB; 205–286 → 422–594 ms | 4,6–5,5 → 4,6–6,2 s |

En los 38 PDF, el texto nuevo es igual al anterior salvo por 1.436 separadores agregados.

**Versionado**

`ContentIndexVersions.ExtractorVersion` cambia cuando cambia el texto que produce un extractor. Al iniciar, el Worker descarta los trabajos de otras versiones y vuelve a encolar los EPUB y PDF; el texto anterior se sigue pudiendo buscar hasta que se reemplaza.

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
$env:ITARSH_CATALOG_PATH = "$env:TEMP\itarsh-prueba\catalog.db"
dotnet run --project src/Itarsh.Desktop
```

Para una comprobación automatizada: `dotnet test Itarsh.slnx`.
