param([string]$Out = 'build-0.7.0',[switch]$Test)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $fx = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $fx 'csc.exe'
    $options = @('/nologo','/codepage:65001','/optimize+','/platform:x64','/r:System.Web.Extensions.dll')
    $wpf = @('/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Xaml.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll')
    foreach ($lib in 'WindowsBase','PresentationCore','PresentationFramework','UIAutomationClient','UIAutomationTypes') { $wpf += "/r:$fx\WPF\$lib.dll" }
    $source = @(Get-ChildItem -File src/*.cs | Where-Object { $_.Name -ne 'UsageHook.cs' } | ForEach-Object FullName)
    $null = New-Item -ItemType Directory -Path $Out -Force
    & $compiler @options @wpf /target:winexe "/out:$Out\CodexUsageMonitor.exe" @source
    if ($LASTEXITCODE) { throw 'Monitor compilation failed' }
    & $compiler @options "/out:$Out\UsageHook.exe" src\UsageHook.cs
    if ($LASTEXITCODE) { throw 'Hook compilation failed' }
    Copy-Item LICENSE,packaging/Install.ps1,packaging/README.md,packaging/prices.json,packaging/PRICE-TABLE-LICENSE.txt -Destination $Out
    if ($Test) {
        $null = New-Item -ItemType Directory -Path qa-07 -Force
        & $compiler @options @wpf /main:CodexUsageMonitor.BillTests /out:qa-07\BillTests.exe @source probe\BillTests.cs probe\ReviewTests.cs
        if ($LASTEXITCODE) { throw 'Bill test compilation failed' }
        & $compiler @options @wpf /main:CodexUsageMonitor.FollowTests /out:qa-07\FollowTests.exe @source probe\FollowTests.cs
        if ($LASTEXITCODE) { throw 'Test compilation failed' }
        Copy-Item "$Out/prices.json" -Destination qa-07
        & .\qa-07\FollowTests.exe
        if ($LASTEXITCODE) { throw 'Follow tests failed' }
        & .\qa-07\BillTests.exe
        if ($LASTEXITCODE) { throw 'Bill tests failed' }
        $proof = Join-Path $PWD 'qa-07\demo'
        & "$Out\CodexUsageMonitor.exe" --smoke $proof | Out-Null
        if ($LASTEXITCODE) { throw 'Render failed' }
        $result = Get-Content -LiteralPath "$proof/smoke-result.json" -Raw | ConvertFrom-Json
        if ($result.source -ne 'synthetic' -or $result.panels.Count -ne 8) { throw 'Missing demo pages' }
        $result
    }
} finally { Pop-Location }
