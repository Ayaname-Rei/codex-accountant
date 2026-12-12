[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexUsageMonitor'),
    [string]$Project,
    [string]$IndexRoot,
    [switch]$Start,
    [switch]$SkipRegister,
    [switch]$SkipShortcut,
    [switch]$CompanionOnly
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
if ($root.Length -lt 4 -or $root -match '[\r\n%]') { throw 'Choose a dedicated installation folder.' }
$appRoot = Join-Path $root 'App'
$version = '0.8.0'
$app = Join-Path $appRoot $version
$data = Join-Path $root 'Data'
$previous = $app
foreach ($candidate in '0.8.0','0.7.0','0.6.0','0.5.0','0.4.0','0.3.0','0.2.0') {
    $dir = Join-Path $appRoot $candidate
    if ((Test-Path -LiteralPath (Join-Path $dir 'UsageHook.exe')) -and (Test-Path -LiteralPath (Join-Path $dir 'CodexUsageMonitor.exe'))) {
        $previous = $dir
        break
    }
}
$previousExe = Join-Path $previous 'CodexUsageMonitor.exe'
$legacyExe = Join-Path $appRoot 'CodexUsageMonitor.exe'

function Stop-PreviousMonitor([string[]]$ExecutablePaths) {
    foreach ($process in Get-Process -Name CodexUsageMonitor -ErrorAction SilentlyContinue) {
        if ($ExecutablePaths -inotcontains $process.Path) { continue }
        $null = $process.CloseMainWindow()
        if (-not $process.WaitForExit(900)) {
            Stop-Process -InputObject $process -ErrorAction Stop
            if (-not $process.WaitForExit(2500)) { throw 'The previous monitor is still running.' }
        }
    }
}

if ($IndexRoot) {
    $IndexRoot = (Get-Item -LiteralPath $IndexRoot).FullName
    foreach ($indexFile in 'session_index.jsonl','state_5.sqlite') {
        if (!(Test-Path -LiteralPath (Join-Path $IndexRoot $indexFile) -PathType Leaf)) { throw 'Missing conversation metadata index.' }
    }
}
function Save-IndexRoot {
    $decoder = Get-Command zstd.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($decoder) { [IO.File]::WriteAllText((Join-Path $data 'zstd.path'),$decoder.Source,[Text.UTF8Encoding]::new($false)) }
    if ($IndexRoot) { [IO.File]::WriteAllText((Join-Path $data 'index-root.txt'), $IndexRoot, [Text.UTF8Encoding]::new($false)) }
}

if ($CompanionOnly) {
    $hook = Join-Path $previous 'UsageHook.exe'
    if (!(Test-Path -LiteralPath $previousExe -PathType Leaf) -or !(Test-Path -LiteralPath $hook -PathType Leaf) -or
        !(Test-Path -LiteralPath (Join-Path $data 'usage.sqlite') -PathType Leaf)) {
        throw 'No existing compatible installation was found for a companion-only update.'
    }
    $original = (Get-FileHash -LiteralPath $previousExe -Algorithm SHA256).Hash
    $incoming = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'CodexUsageMonitor.exe') -Algorithm SHA256).Hash
    if ($original -ne $incoming) {
        $stage = "$previousExe.0.8.0.pending"
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CodexUsageMonitor.exe') -Destination $stage -Force
        Stop-PreviousMonitor @($previousExe)
        [IO.File]::Replace($stage, $previousExe, "$previousExe.$($original.Substring(0,12)).bak")
    }
    $prices = Join-Path $previous 'prices.json'
    $priceSource = Join-Path $PSScriptRoot 'prices.json'
    $priceHash = (Get-FileHash -LiteralPath $prices).Hash
    if ($priceHash -ne (Get-FileHash -LiteralPath $priceSource).Hash) {
        Copy-Item -LiteralPath $priceSource -Destination "$prices.0.8.0.pending" -Force
        [IO.File]::Replace("$prices.0.8.0.pending",$prices,"$prices.$($priceHash.Substring(0,12)).bak")
    }
    Save-IndexRoot
    if ($Start) {
        Start-Process -FilePath $previousExe -ArgumentList ('--home "' + $data + '"') -WorkingDirectory $previous -WindowStyle Hidden
    }
    [pscustomobject]@{ App = $previousExe; Data = $data; CompanionVersion = $version; ExistingHookKept = $true }
    return
}
$market = Join-Path $root 'Marketplace'
$marketConfig = Join-Path $market '.agents\plugins'
$plugin = Join-Path $market 'plugins\usage-monitor'
$spool = Join-Path $data 'spool'
$allowed = Join-Path $data 'projects.txt'
$null = New-Item -ItemType Directory -Force -Path $app,$data,$spool,$marketConfig,"$plugin\.codex-plugin","$plugin\hooks"
Save-IndexRoot
foreach ($file in @('CodexUsageMonitor.exe','prices.json','PRICE-TABLE-LICENSE.txt','UsageHook.exe')) {
    $source = Join-Path $PSScriptRoot $file
    $destination = Join-Path $app $file
    if ((Test-Path -LiteralPath $destination) -and
        (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash) { continue }
    Copy-Item -LiteralPath $source -Destination $destination -Force
}
if ($Project) {
    $projectDir = (Get-Item -LiteralPath $Project).FullName
    if (-not (Test-Path -LiteralPath $projectDir -PathType Container) -or $projectDir.TrimEnd('\').Length -lt 3) {
        throw 'Choose an existing project folder, rather than a drive root.'
    }
    $roots = if (Test-Path -LiteralPath $allowed) { @(Get-Content -LiteralPath $allowed) } else { @() }
    if ($roots -notcontains $projectDir) { Add-Content -LiteralPath $allowed -Value $projectDir -Encoding UTF8 }
}

# Hook command syntax is Windows PowerShell. The helper receives its standard input
# from Codex and returns without stdout.
$commandArgs = @("$app\UsageHook.exe", $spool, $allowed) | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }
$command = '& ' + ($commandArgs -join ' ')
$events = [ordered]@{}
foreach ($name in @('PreModelRequest','PostModelRequest','SessionStart','Stop','Interrupt','SubagentStart','SubagentStop','UserPromptSubmit')) {
    $events[$name] = @(@{ hooks = @(@{ type = 'command'; command = $command; timeout = 1 }) })
}
function Write-JsonFile($Path, $Value) {
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $Value -Depth 9), [Text.UTF8Encoding]::new($false))
}
Write-JsonFile "$plugin\hooks\hooks.json" @{ hooks = $events }
Write-JsonFile "$plugin\.codex-plugin\plugin.json" @{
    name = 'usage-monitor'; version = $version
    description = 'Shows Codex conversation usage in a window-attached companion.'
    interface = @{ displayName = 'Codex 用量监控'; shortDescription = '本机请求状态、Token 与费用估算'; category = 'Engineering' }
}
Write-JsonFile "$marketConfig\marketplace.json" @{
    name = 'codex-usage-monitor-local'
    interface = @{ displayName = 'Codex 用量监控 · 本机' }
    plugins = @(@{ name = 'usage-monitor'; source = @{ source = 'local'; path = './plugins/usage-monitor' }; policy = @{ installation = 'AVAILABLE'; authentication = 'ON_USE' }; category = 'Engineering' })
}

if (-not $SkipRegister) {
    $package = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
    if (-not $package) { throw 'Windows Codex desktop package was not found.' }
    $engine = Join-Path $package.InstallLocation 'app\resources\codex.exe'
    & $engine plugin marketplace add $market --json
    if ($LASTEXITCODE -ne 0) { throw 'Could not register the local Codex marketplace.' }
    & $engine plugin add 'usage-monitor@codex-usage-monitor-local' --json
    if ($LASTEXITCODE -ne 0) { throw 'Could not install the local Codex plugin.' }
}

$exe = Join-Path $app 'CodexUsageMonitor.exe'
$arguments = '--home "' + $data + '"'
if (-not $SkipShortcut) {
    $programs = [Environment]::GetFolderPath('Programs')
    $shortcutShell = New-Object -ComObject WScript.Shell
    $shortcut = $shortcutShell.CreateShortcut((Join-Path $programs 'Codex 用量监控.lnk'))
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $app
    $shortcut.Arguments = $arguments
    $shortcut.Save()
}
if ($Start) {
    Stop-PreviousMonitor @($legacyExe, $previousExe)
    Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $app -WindowStyle Hidden
}
[pscustomobject]@{ App = $exe; Data = $data; Marketplace = $market; Plugin = 'usage-monitor@codex-usage-monitor-local' }
