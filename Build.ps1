param([string]$Out = 'build-0.8.0',[switch]$Test,[switch]$DesktopTest,[switch]$Editor)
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
    if ($Editor) {
        & $compiler @options @wpf /main:CodexUsageMonitor.EditorBridge "/out:$Out\CodexMeter.exe" @source vscode\Bridge.cs
        if ($LASTEXITCODE) { throw 'Editor meter compilation failed' }
        Copy-Item packaging/prices.json -Destination $Out
        if ($Test) {
            & $compiler @options @wpf /main:CodexUsageMonitor.EditorTests "/out:$Out\EditorTests.exe" @source vscode\Bridge.cs probe\EditorTests.cs
            if ($LASTEXITCODE) { throw 'Editor test compilation failed' }
            & "$Out\EditorTests.exe"
            if ($LASTEXITCODE) { throw 'Editor tests failed' }
        }
        return
    }
    & $compiler @options @wpf /target:winexe "/out:$Out\CodexUsageMonitor.exe" @source
    if ($LASTEXITCODE) { throw 'Monitor compilation failed' }
    & $compiler @options "/out:$Out\UsageHook.exe" src\UsageHook.cs
    if ($LASTEXITCODE) { throw 'Hook compilation failed' }
    Copy-Item LICENSE,packaging/Install.ps1,packaging/README.md,packaging/prices.json,packaging/PRICE-TABLE-LICENSE.txt -Destination $Out
    if ($Test -or $DesktopTest) {
        $null = New-Item -ItemType Directory -Path qa-08 -Force
        & $compiler @options @wpf /main:CodexUsageMonitor.BillTests /out:qa-08\BillTests.exe @source probe\BillTests.cs probe\ReviewTests.cs probe\PerformanceTests.cs
        if ($LASTEXITCODE) { throw 'Bill test compilation failed' }
        & $compiler @options @wpf /main:CodexUsageMonitor.FollowTests /out:qa-08\FollowTests.exe @source probe\FollowTests.cs
        if ($LASTEXITCODE) { throw 'Test compilation failed' }
        if ($DesktopTest) {
            & $compiler @options @wpf /main:CodexUsageMonitor.DesktopTimingTests /out:qa-08\DesktopTimingTests.exe @source probe\DesktopTimingTests.cs
            if ($LASTEXITCODE) { throw 'Desktop timing test compilation failed' }
            & .\qa-08\DesktopTimingTests.exe
            if ($LASTEXITCODE) { throw 'Desktop timing test failed' }
        }
        Copy-Item "$Out/prices.json" -Destination qa-08
        & .\qa-08\FollowTests.exe
        if ($LASTEXITCODE) { throw 'Follow tests failed' }
        & .\qa-08\BillTests.exe
        if ($LASTEXITCODE) { throw 'Bill tests failed' }
        $proof = Join-Path $PWD 'qa-08\demo'
        & "$Out\CodexUsageMonitor.exe" --smoke $proof | Out-Null
        if ($LASTEXITCODE) { throw 'Render failed' }
        $result = Get-Content -LiteralPath "$proof/smoke-result.json" -Raw | ConvertFrom-Json
        if ($result.source -ne 'synthetic' -or $result.panels.Count -ne 8) { throw 'Missing demo pages' }
        $result
    }
} finally { Pop-Location }
