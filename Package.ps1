#Requires -Version 7.0
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $version = '0.5.0'
    $out = "build-$version"
    & ./Build.ps1 -Out $out -Test
    $app = [Reflection.AssemblyName]::GetAssemblyName((Resolve-Path "$out/CodexUsageMonitor.exe").Path)
    if ($app.Version.ToString(3) -ne $version) { throw 'Assembly version mismatch' }

    # Only ship these files, even when a developer has other files in their build directory.
    $files = 'CodexUsageMonitor.exe','UsageHook.exe','prices.json','Install.ps1','README.md','LICENSE','PRICE-TABLE-LICENSE.txt'
    $paths = foreach ($name in $files) { (Get-Item -LiteralPath "$out/$name").FullName }
    $null = New-Item -ItemType Directory -Force -Path dist
    $name = "CodexUsageMonitor-$version-windows-x64.zip"
    $zip = Join-Path 'dist' $name
    Compress-Archive -LiteralPath $paths -DestinationPath $zip -Force
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $zip).Path)
    try {
        if (Compare-Object $files $archive.Entries.FullName) { throw 'Unexpected ZIP contents' }
    } finally { $archive.Dispose() }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
    Set-Content -Encoding ascii -LiteralPath "$zip.sha256" -Value "$hash  $name"
    Write-Output "$hash  $name"
} finally { Pop-Location }
