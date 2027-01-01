<p align="center">
  <img src="docs/img/icono.png" alt="Icono de Itarsh: un guanaco leyendo un libro" width="128">
</p>

<h1 align="center">Itarsh</h1>

<p align="center">
  Catálogo local para encontrar tus archivos por nombre, ruta o contenido.<br>
  Windows · .NET 10 · SQLite · Licencia MIT · <strong>Beta</strong>
</p>

<p align="center">
  <strong>Español</strong> · <a href="README.en.md">English</a> ·
  <a href="https://ideaworks.com.ar/software/itarsh/">Ficha del proyecto</a>
</p>

![Itarsh con una biblioteca de ejemplo](docs/img/principal.png)

Itarsh recorre las carpetas que le indiques y guarda un índice en tu equipo. Los archivos quedan donde están: no los mueve, no los copia ni los modifica. *Itarsh* significa «encontrar» en tehuelche.

## Qué hace

- **Cataloga cualquier tipo de archivo** de una o varias carpetas: nombre, ruta, tamaño y fechas.
- **Busca por fragmentos de nombre o ruta**, sin distinguir mayúsculas ni acentos, con filtros por tipo y carpeta.
- **Busca dentro de EPUB y PDF**: palabras completas (todas deben aparecer) o frases entre comillas, con el fragmento donde se encontraron.
- **Reescanea de forma incremental** y conserva el registro de archivos renombrados o movidos cuando NTFS o ReFS permiten confirmar que son los mismos.
- **Recuerda lo que no está conectado**: si una unidad desaparece, la carpeta queda como no disponible sin perder sus registros.
- Exclusiones por carpeta, apertura del archivo, «mostrar en la carpeta» y tema claro u oscuro.

| Búsqueda por contenido | Tema oscuro |
| --- | --- |
| ![Búsqueda de «guanaco» dentro de libros y documentos](docs/img/contenido.png) | ![Búsqueda por nombre con el tema oscuro](docs/img/noche.png) |

Las capturas usan archivos inventados.

## Instalación

Requisitos: Windows 10 o posterior de 64 bits. El paquete incluye .NET; no hace falta instalar nada más.

1. Descargá `Itarsh-<versión>-win-x64.zip` desde [Releases](https://github.com/jabrugger/itarsh/releases).
2. Opcional: compará el hash con el archivo `.sha256` publicado junto al ZIP (`Get-FileHash .\Itarsh-*.zip`).
3. Descomprimí en la carpeta que quieras y ejecutá `Itarsh.exe`.

El ejecutable **no está firmado**: Windows SmartScreen puede advertir la primera vez. Si confiás en el origen, elegí «Más información» → «Ejecutar de todas formas».

Para desinstalar, borrá la carpeta del programa y, si querés eliminar el catálogo, `%LOCALAPPDATA%\Itarsh`.

## Uso

1. **Agregar carpeta**: se cataloga en el momento; podés buscar mientras avanza.
2. Escribí en el buscador. El selector de la derecha alterna entre **Nombres y rutas** y **Contenido**.
3. Doble clic abre el archivo con su programa predeterminado.
4. **Escanear** actualiza la carpeta elegida después de cambios en el disco.
5. El botón de carpeta administra exclusiones; el de la papelera quita la carpeta del catálogo **sin borrar archivos**.

El texto de EPUB y PDF se extrae en segundo plano. La barra inferior muestra cuántos faltan y permite pausar.

## Tus datos

Itarsh no abre conexiones de red ni envía información. El catálogo se guarda en `%LOCALAPPDATA%\Itarsh\catalog.db` e incluye las rutas de tus archivos y el **texto de tus EPUB y PDF**, comprimido pero **sin cifrar**. Tratá ese archivo con el mismo cuidado que los originales.

La variable `ITARSH_CATALOG_PATH` permite usar otro catálogo, por ejemplo para probar.

## Límites conocidos

- **PDF**: no hay OCR; los PDF escaneados o cifrados no se indexan por contenido. Si un PDF separa las palabras de una línea sólo por posición, sin guardar el espacio, quedan pegadas y la búsqueda por palabra no las encuentra. El orden de lectura puede fallar con columnas o tablas.
- El contenido sólo se indexa en EPUB y PDF (no en DOCX, TXT ni otros).
- El escaneo es manual: no se vigilan cambios en las carpetas.
- No hay vista previa ni miniaturas.
- La interfaz está sólo en español.
- En unidades de red, FAT o exFAT, mover un archivo cuenta como baja y alta.
- Los cambios se detectan por tamaño y fecha; no se calculan hashes.
- Al ser Beta, una versión futura puede requerir borrar el catálogo y volver a escanear.
- Probado con catálogos sintéticos de 100.000 archivos y colecciones reales chicas; no con grandes bibliotecas reales.

## Compilar desde el código

Con el [SDK de .NET 10](https://dotnet.microsoft.com/download) o posterior:

```powershell
dotnet build Itarsh.slnx
dotnet test Itarsh.slnx
dotnet run --project src/Itarsh.Desktop
```

Para armar el ZIP de distribución:

```powershell
powershell -ExecutionPolicy Bypass -File tools/publicar.ps1
```

## Documentación

- [Arquitectura y comportamiento](docs/arquitectura.md)
- [Banco de pruebas y mediciones](docs/banco-de-pruebas.md)
- [Cambios](CHANGELOG.md) · [Seguridad](SECURITY.md) · [Cómo contribuir](CONTRIBUTING.md)

## Licencia

[MIT](LICENSE) © 2026 Jorge Andrés Brugger · ideaworks. Los [componentes de terceros](THIRD-PARTY-NOTICES.md) conservan sus licencias.
