# Itarsh

Catálogo local para encontrar y consultar cualquier archivo de una colección, sin importar su origen o ubicación.

Prioridades: búsquedas rápidas, bajo consumo de recursos y vista previa integrada.

TeleVault descarga. NomiFix organiza. Itarsh encuentra.

## Estado

Primera versión con correcciones de identidad y uso: el catálogo distingue archivos iguales salvo acentos, recupera archivos que reaparecen, no inventa renombrados por tamaño y fecha, permite recorrer todos los resultados y busca en todas las carpetas por defecto.

Esta iteración suma identidad de archivo de 128 bits en NTFS/ReFS, catalogación de archivos de OneDrive a petición, escaneo por lotes con identidad en la misma pasada, consultas mixtas con FTS y paginación por cursor. El esquema base es ahora una versión 1 compacta con IDs binarios, fechas en ticks UTC y FTS con contenido externo. También se completa la interfaz básica: quitar raíces, cancelar escaneos, exclusiones por raíz y resaltado de coincidencias. La suite tiene 107 pruebas.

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
| `tools/Itarsh.Bench` | Banco de pruebas de catálogo, consultas y paginación, con base temporal aislada. |
| `tests/Itarsh.Tests` | Pruebas del planificador, del catálogo, de la búsqueda, del esquema y de la interfaz (view model). |

`Itarsh.Worker` (extracción en proceso auxiliar) todavía no existe.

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

La base nueva se crea como **versión 1 compacta**: `id` y `root_id` son BLOB de 16 bytes, las fechas son ticks UTC en `INTEGER`, y el FTS usa contenido externo (`content = 'files'`) con triggers que usan el comando `'delete'` para actualizar el índice. `files.seq` es `INTEGER PRIMARY KEY` y `id` es BLOB único; el índice apunta a `content_rowid = 'seq'`, así un `VACUUM`, un volcado o una restauración no pueden desalinear el FTS de los archivos. Se conserva `relative_path_key` para la identidad de ruta; no se depende de una collation personalizada. Una base creada por las versiones previas de esta etapa no se migra: se rechaza con un mensaje para eliminarla, ya que no existían catálogos reales.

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

### Banco de contenido EPUB

El mismo ejecutable tiene un modo para analizar almacenamiento de contenido. Siempre lee los EPUB sin modificarlos y crea bases nuevas en una carpeta de salida:

```powershell
dotnet run -c Release --project tools/Itarsh.Bench -- --content "RUTA_EPUB" --sample 60 --seed 12345 --out "RUTA_SALIDA" --keep
```

La extracción sigue el `spine` del OPF, respeta el orden de lectura, ignora scripts, estilos y recursos no textuales, y no hace OCR. Un EPUB se guarda como un único documento; las frases pueden cruzar sus capítulos. Las extracciones incompletas por límites no se insertan como si fueran completas.

Bases comparadas:

| Base | Almacenamiento | Índice |
| --- | --- | --- |
| A | texto UTF-8 sin comprimir | ninguno |
| B | texto UTF-8 sin comprimir | FTS5 `unicode61` con contenido externo |
| C | sin texto | sólo FTS5 `unicode61` contentless |
| D | texto comprimido con zlib en SQLite | FTS5 `unicode61` contentless |
| E | texto UTF-8 sin comprimir | FTS5 `trigram` con contenido externo |

Las bases B, C y D usan `unicode61 remove_diacritics 2` y `detail=full` para conservar posiciones de frase. E usa `trigram remove_diacritics 2`: sus búsquedas son de subcadena y no son equivalentes a las de palabra. Los fragmentos de D se calculan descomprimiendo sólo los resultados de la página; no se vuelve a leer el EPUB.

Límites por archivo: 256 MB de EPUB, 32 MB por entrada descomprimida, 512 MB de descompresión acumulada, 64 MB de texto, 2.000 ítems de spine, 10.000 entradas ZIP y 60 s. Si se supera uno, el archivo queda como limitado y no se usa para las bases.

El pico de espacio temporal y la memoria del proceso no se miden de forma fiable. No hay OCR ni extracción fuera del texto del spine.

La corrida escribe `documents.csv`, `bases.csv`, `queries.csv`, `snippets.csv` y `summary.md` en la carpeta de salida, que debe quedar fuera del repositorio o dentro de una carpeta ignorada. `--sample 0` procesa toda la colección; `--seed` fija la muestra; `--keep` conserva la corrida.

## Limitaciones conocidas

- No se extrae texto de documentos: la búsqueda usa sólo nombre y ruta.
- No hay vista previa, miniaturas ni proceso `Itarsh.Worker`.
- No hay integración con NomiFix ni con TeleVault.
- El escaneo se inicia manualmente; `FileSystemWatcher` todavía no programa trabajos.
- En volúmenes sin identidad nativa fiable, mover o renombrar un archivo lo trata como baja más alta.
- Los cambios de contenido se detectan por tamaño y fecha; no se calculan hashes de la colección.
- Una búsqueda compuesta sólo por términos de una o dos letras todavía recorre la tabla.
- La base ocupa alrededor de 630 bytes por archivo con 100 000 archivos sintéticos; la colección real medida tiene 100 PDF y 0,2 MB de catálogo.
- Las mediciones cubren 100 000 archivos sintéticos y una colección real de 100 archivos; falta comparar con Firebird.

## Próximos pasos

1. Extracción de PDF y EPUB en `Itarsh.Worker`, con cola persistente, límites y verificación de versión.
2. FTS5 sobre el texto extraído y estado de indexación visible en los resultados.
3. Vista previa bajo demanda con WebView2.
4. Reconciliación al iniciar, `FileSystemWatcher` agrupado y raíces de red.
5. Contratos versionados con NomiFix y observación de salidas de TeleVault.
6. Comparar SQLite con Firebird usando el banco y una colección grande.

## El nombre

Itarsh significa «encontrar» en tehuelche. El nombre vincula el proyecto con la Patagonia y con su propósito: encontrar y consultar los archivos de una colección, cualquiera sea su origen o ubicación.
