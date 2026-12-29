#Requires -Version 5.1
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $package = Get-Content -LiteralPath vscode/package.json -Encoding utf8 -Raw | ConvertFrom-Json
    $out='qa-vscode/bridge'
    & ./Build.ps1 -Editor -Out $out -Test
    & node --check vscode/extension.js
    if ($LASTEXITCODE) {throw 'Invalid extension script'}
    & node vscode/test.js
    if ($LASTEXITCODE) {throw 'Extension tests failed'}
    & node vscode/test_windows.js
    if ($LASTEXITCODE) {throw 'Windows account tests failed'}
    & node vscode/test_history.js
    if ($LASTEXITCODE) {throw 'Quota history tests failed'}
    & node vscode/test_archive.js "$out/CodexMeter.exe"
    if ($LASTEXITCODE) {throw 'Compressed metering tests failed'}
    & python -I -B -S vscode/test_wsl.py
    if ($LASTEXITCODE) {throw 'WSL metering tests failed'}
    $null=New-Item -ItemType Directory -Force -Path dist
    $dest = "dist/$($package.name)-$($package.version)-win32-x64.vsix"
    $payload=[ordered]@{
        'package.json'='vscode/package.json'
        'extension.js'='vscode/extension.js'
        'windows.js'='vscode/windows.js'
        'archive.js'='vscode/archive.js'
        'history.js'='vscode/history.js'
        'wsl_meter.py'='vscode/wsl_meter.py'
        'panel.html'='vscode/panel.html'
        'README.md'='vscode/README.md'
        'LICENSE.txt'='LICENSE'
        'CodexMeter.exe'="$out/CodexMeter.exe"
        'prices.json'='packaging/prices.json'
        'PRICE-TABLE-LICENSE.txt'='packaging/PRICE-TABLE-LICENSE.txt'
    }
    $metadata=[ordered]@{
        'extension.vsixmanifest'=@"
<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Language="en-US" Id="$($package.name)" Version="$($package.version)" Publisher="$($package.publisher)" TargetPlatform="win32-x64" />
    <DisplayName>$($package.displayName)</DisplayName>
    <Description xml:space="preserve">$($package.description)</Description>
    <Categories>Other</Categories>
    <Properties>
      <Property Id="Microsoft.VisualStudio.Code.Engine" Value="$($package.engines.vscode)" />
      <Property Id="Microsoft.VisualStudio.Code.ExtensionKind" Value="ui" />
      <Property Id="Microsoft.VisualStudio.Code.ExecutesCode" Value="true" />
    </Properties>
    <License>extension/LICENSE.txt</License>
  </Metadata>
  <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code" /></Installation>
  <Dependencies />
  <Assets>
    <Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" />
    <Asset Type="Microsoft.VisualStudio.Services.Content.Details" Path="extension/README.md" Addressable="true" />
    <Asset Type="Microsoft.VisualStudio.Services.Content.License" Path="extension/LICENSE.txt" Addressable="true" />
  </Assets>
</PackageManifest>
"@
        '[Content_Types].xml'=@'
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="vsixmanifest" ContentType="text/xml"/>
  <Default Extension="json" ContentType="application/json"/>
  <Default Extension="html" ContentType="text/html"/>
  <Default Extension="js" ContentType="application/javascript"/>
  <Default Extension="py" ContentType="text/plain"/>
  <Default Extension="exe" ContentType="application/octet-stream"/>
  <Default Extension="txt" ContentType="text/plain"/>
  <Default Extension="md" ContentType="text/markdown"/>
</Types>
'@
    }
    $stream=[IO.File]::Create((Join-Path $PWD $dest))
    try {
        $zip=[IO.Compression.ZipArchive]::new($stream,'Create')
        try {
            foreach ($key in $metadata.Keys) {
                $null=[xml]$metadata[$key]
                $writer=[IO.StreamWriter]::new($zip.CreateEntry($key).Open(),[Text.UTF8Encoding]::new($false))
                try {$writer.Write($metadata[$key])} finally {$writer.Dispose()}
            }
            foreach ($key in $payload.Keys) {
                $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Resolve-Path -LiteralPath $payload[$key]).Path,"extension/$key")
            }
        } finally {$zip.Dispose()}
    } finally {$stream.Dispose()}
    $hash=(Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Encoding ascii -LiteralPath "$dest.sha256" -Value "$hash  $([IO.Path]::GetFileName($dest))"
    "$dest  $hash"
} finally {Pop-Location}
