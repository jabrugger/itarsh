# Arma el ZIP de distribución (autocontenido, win-x64) y su SHA-256 en publish/.
# No publica nada en GitHub.
$ErrorActionPreference = 'Stop'
$raiz = Split-Path $PSScriptRoot -Parent
Set-Location $raiz

[xml]$props = Get-Content Directory.Build.props -Raw -Encoding UTF8
$version = ([string]$props.Project.PropertyGroup.Version).Trim()
$nombre = "Itarsh-$version-win-x64"
$destino = Join-Path $raiz "publish\$nombre"
$zip = "$destino.zip"
Remove-Item $destino, $zip, "$zip.sha256" -Recurse -Force -ErrorAction SilentlyContinue

dotnet test Itarsh.slnx -c Release
if ($LASTEXITCODE -ne 0) { throw 'Las pruebas fallaron.' }

dotnet publish src/Itarsh.Desktop -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -o $destino
if ($LASTEXITCODE -ne 0) { throw 'Falló la publicación.' }

Copy-Item LICENSE, THIRD-PARTY-NOTICES.md, CHANGELOG.md $destino
@(
    "Itarsh $version"
    'Ejecutá Itarsh.exe. Documentación / documentation:'
    'https://github.com/jabrugger/itarsh'
) | Set-Content (Join-Path $destino 'LEEME.txt') -Encoding UTF8

# Licencia y avisos de los runtimes de .NET incluidos en el ejecutable.
$assets = Get-Content src/Itarsh.Desktop/obj/project.assets.json -Raw | ConvertFrom-Json
$paquetes = @($assets.packageFolders.PSObject.Properties.Name)[0]
$descargas = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies
foreach ($runtime in $descargas | Where-Object { $_.name -match '^Microsoft\.(NETCore|WindowsDesktop)\.App\.Runtime\.win-x64$' }) {
    $v = $runtime.version.Trim('[', ']').Split(',')[0]
    $origen = Join-Path $paquetes "$($runtime.name.ToLowerInvariant())\$v"
    $licencias = New-Item -ItemType Directory -Force (Join-Path $destino "licencias\$($runtime.name)")
    Get-ChildItem $origen -File | Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY)' } | Copy-Item -Destination $licencias
}

Compress-Archive -Path "$destino\*" -DestinationPath $zip
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $nombre.zip" | Set-Content "$zip.sha256" -Encoding ascii
Write-Host "Listo: $zip"
