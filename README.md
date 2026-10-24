# Itarsh

Catálogo local para encontrar y consultar cualquier archivo de una colección, sin importar su origen o ubicación.

Prioridades: búsquedas rápidas, bajo consumo de recursos y vista previa integrada.

TeleVault descarga. NomiFix organiza. Itarsh encuentra.

## Estado

Primera versión con correcciones de identidad y uso: el catálogo distingue archivos iguales salvo acentos, recupera archivos que reaparecen, no inventa renombrados por tamaño y fecha, permite recorrer todos los resultados y busca en todas las carpetas por defecto.

La propuesta técnica completa está en `Documentos/Itarsh_arquitectura_basica_propuesta.docx` y la presentación en `Documentos/Itarsh_presentacion.docx`.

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
| `tests/Itarsh.Tests` | Pruebas del planificador, del catálogo, de la búsqueda, de las migraciones y de la interfaz (view model). |

`Itarsh.Worker` (extracción en proceso auxiliar) todavía no existe.

## Qué hace hoy

- Agrega una o varias carpetas como raíces del catálogo, sin mover ni copiar archivos.
- Escanea en segundo plano y guarda nombre, ruta relativa, extensión, tamaño y fechas.
- Reescanea de forma incremental: sólo escribe archivos nuevos, modificados o con la ruta corregida.
- Confirma ausencias únicamente cuando el recorrido terminó completo y sin errores de acceso.
- Restaura el registro cuando un archivo ausente reaparece en la misma ruta, aunque el tamaño y la fecha coincidan: conserva el ID, vuelve a estado presente sin incrementar `content_version`.
- Corrige la ruta guardada cuando el nombre real del disco cambia sólo de mayúsculas o de acentos.
- Marca una raíz como no disponible si la carpeta o la unidad desaparecen, sin dar de baja sus archivos.
- Busca por fragmentos de nombre o ruta, sin distinguir mayúsculas ni acentos (`añoranza` = `anoranza`), con filtros por carpeta, tipo y fecha de modificación.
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

La migración 3 agrega las claves de ruta, recalcula las filas existentes y reemplaza los índices únicos sin borrar datos. La migración 2 reconstruye el índice FTS de las filas ya catalogadas.

### Renombrados y movimientos

No se infiere un renombrado a partir de tamaño y fecha: esa combinación no demuestra que sea el mismo archivo.

Un archivo que cambia de ubicación conserva su ID sólo si la identidad nativa de archivo y volumen lo confirma y esa identidad corresponde a un único registro candidato. Si hay ambigüedad o no hay evidencia, se registra un archivo nuevo y se confirma la ausencia anterior sólo cuando el recorrido fue completo.

La identidad se captura con `GetFileInformationByHandle` para archivos nuevos o que todavía no la tienen:

- Sólo se usa en volúmenes locales NTFS o ReFS, donde el identificador se mantiene entre renombrados.
- Se omite en unidades de red, FAT/exFAT y carpetas UNC. En esos casos un movimiento se trata como baja más alta, sin fusionar registros.
- Requiere abrir un identificador por archivo la primera vez que se cataloga o cuando falta la identidad. No se recalculan hashes ni se recorre toda la biblioteca en cada escaneo.
- Los enlaces duros comparten identidad; si hay más de un registro candidato, no se fusiona ninguno.
- Windows puede reutilizar un identificador después de eliminar un archivo. Es un límite conocido de la identidad nativa.

### Búsqueda e índice

SQLite usa FTS5 con tokenizador `trigram` (`Migrations/002_search_fts.sql`). Si el SQLite en uso no incluye ese módulo, la migración se omite y la búsqueda cae a `LIKE` sobre las columnas plegadas; el catálogo sigue funcionando. Los términos de menos de tres caracteres también usan `LIKE`, porque el índice trigram no puede resolverlos.

La primera página no calcula totales: pide 201 filas, muestra 200 y usa la fila extra sólo para saber si hay más. El orden es determinista por nombre plegado e ID.

### Escritura y recuperación

Las escrituras pasan por un único coordinador y transacciones cortas; las lecturas usan conexiones separadas. Antes de aplicar migraciones pendientes se crea una copia coherente con la API de backup de SQLite.

## Limitaciones conocidas

- No se extrae texto de documentos: la búsqueda usa sólo nombre y ruta.
- No hay vista previa, miniaturas ni proceso `Itarsh.Worker`.
- No hay integración con NomiFix ni con TeleVault.
- El escaneo se inicia manualmente; `FileSystemWatcher` todavía no programa trabajos.
- No hay forma de quitar una raíz desde la interfaz ni exclusiones configurables por raíz.
- En volúmenes sin identidad nativa fiable, mover o renombrar un archivo lo trata como baja más alta.
- Los cambios de contenido se detectan por tamaño y fecha; no se calculan hashes de la colección.
- No hay mediciones de rendimiento ni comparación con Firebird.

## Próximos pasos

1. Extracción de PDF y EPUB en `Itarsh.Worker`, con cola persistente, límites y verificación de versión.
2. FTS5 sobre el texto extraído y estado de indexación visible en los resultados.
3. Vista previa bajo demanda con WebView2.
4. Reconciliación al iniciar, `FileSystemWatcher` agrupado y raíces de red.
5. Contratos versionados con NomiFix y observación de salidas de TeleVault.
6. Banco de pruebas con 100 000 archivos para validar los objetivos de la propuesta.

## El nombre

Itarsh significa «encontrar» en tehuelche. El nombre vincula el proyecto con la Patagonia y con su propósito: encontrar y consultar los archivos de una colección, cualquiera sea su origen o ubicación.
