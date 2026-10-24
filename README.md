# Itarsh

Catálogo local para encontrar y consultar cualquier archivo de una colección, sin importar su origen o ubicación.

Prioridades: búsquedas rápidas, bajo consumo de recursos y vista previa integrada.

TeleVault descarga. NomiFix organiza. Itarsh encuentra.

## Estado

Primera prueba vertical implementada: una carpeta se cataloga en SQLite, el escaneo es incremental y la búsqueda por nombre o ruta funciona desde una interfaz WPF con resultados virtualizados.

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

## Estructura

| Proyecto | Responsabilidad |
| --- | --- |
| `src/Itarsh.Core` | Modelo, contratos y casos de uso. Planificador de escaneos, sin dependencias de SQLite ni de WPF. |
| `src/Itarsh.Infrastructure` | SQLite y FTS5, migraciones, enumeración del sistema de archivos y consultas. |
| `src/Itarsh.Desktop` | Aplicación WPF con MVVM: búsqueda, filtros, resultados virtualizados y acciones sobre archivos. |
| `tests/Itarsh.Tests` | Pruebas del planificador, del catálogo, de la búsqueda y de la integración con archivos reales. |

`Itarsh.Worker` (extracción en proceso auxiliar) todavía no existe: se incorpora con la extracción de texto y las vistas previas.

## Qué hace hoy

- Agrega una o varias carpetas como raíces del catálogo, sin mover ni copiar archivos.
- Escanea en segundo plano y guarda nombre, ruta relativa, extensión, tamaño y fechas.
- Reescanea de forma incremental: sólo escribe archivos nuevos o modificados.
- Confirma ausencias únicamente cuando el recorrido terminó completo y sin errores de acceso.
- Reconoce renombrados por tamaño y fecha de modificación cuando esa combinación identifica a un único registro; si hay ambigüedad, no fusiona.
- Marca una raíz como no disponible si la carpeta o la unidad desaparecen, sin dar de baja sus archivos.
- Busca por fragmentos de nombre o ruta, sin distinguir mayúsculas ni acentos (`añoranza` = `anoranza`), con filtros por raíz, tipo y fecha de modificación.
- Prioriza coincidencias en el nombre sobre coincidencias en la ruta y ordena de forma estable.
- Cancela la búsqueda anterior mientras se escribe y pagina resultados sin calcular totales costosos.
- Abre el archivo o lo muestra en el Explorador.

### Búsqueda e índice

SQLite usa FTS5 con tokenizador `trigram` (`Migraciones/002_search_fts.sql`). Si el SQLite en uso no incluye ese módulo, la migración se omite y la búsqueda cae a `LIKE` sobre columnas plegadas; el catálogo sigue funcionando. Los términos de menos de tres caracteres también usan `LIKE`, porque el índice trigram no puede resolverlos.

### Identidad y recuperación

El identificador interno (`files.id`) no es la ruta ni un hash. La ruta conserva el identificador mientras el archivo esté en el mismo lugar. Los renombrados se detectan por tamaño y fecha únicos; el esquema ya reserva `identity` para la identidad de archivo y volumen cuando la extracción en segundo plano la capture.

Las escrituras pasan por un único coordinador y transacciones cortas; las lecturas usan conexiones separadas. Antes de aplicar migraciones pendientes se crea una copia coherente con la API de backup de SQLite.

## Limitaciones conocidas de esta entrega

- No se extrae texto de documentos: la búsqueda usa sólo nombre y ruta.
- No hay vista previa, miniaturas ni proceso `Itarsh.Worker`.
- No hay integración con NomiFix ni con TeleVault.
- El escaneo se inicia manualmente; `FileSystemWatcher` todavía no programa trabajos.
- No hay forma de quitar una raíz desde la interfaz ni exclusiones configurables por raíz.
- No hay mediciones de rendimiento ni comparación con Firebird.
- La detección de renombrados puede confundir un archivo nuevo con uno ausente si coinciden tamaño y fecha y no hay identidad almacenada.

## Próximos pasos

1. Extracción de PDF y EPUB en `Itarsh.Worker`, con cola persistente, límites y verificación de versión.
2. FTS5 sobre el texto extraído y estado de indexación visible en los resultados.
3. Vista previa bajo demanda con WebView2.
4. Reconciliación al iniciar, `FileSystemWatcher` agrupado y raíces de red.
5. Captura de identidad de archivo y volumen durante la extracción.
6. Contratos versionados con NomiFix y observación de salidas de TeleVault.
7. Banco de pruebas con 100 000 archivos para validar los objetivos de la propuesta.

## El nombre

Itarsh significa «encontrar» en tehuelche. El nombre vincula el proyecto con la Patagonia y con su propósito: encontrar y consultar los archivos de una colección, cualquiera sea su origen o ubicación.
