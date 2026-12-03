param([string]$DataDirectory = '', [switch]$Restart, [switch]$WindowsNotifications)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
foreach ($settingName in @('JOBFLOW_DATA_DIR','DOTNET_ROOT','NUGET_PACKAGES','NPM_CONFIG_CACHE','PLAYWRIGHT_BROWSERS_PATH','JOBFLOW_CODEX_PATH','JOBFLOW_GOOGLE_CLIENT_ID','JOBFLOW_GOOGLE_CLIENT_SECRET')) {
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($settingName, 'Process'))) {
        $savedValue = [Environment]::GetEnvironmentVariable($settingName, 'User')
        if (-not [string]::IsNullOrWhiteSpace($savedValue)) { [Environment]::SetEnvironmentVariable($settingName, $savedValue, 'Process') }
    }
}
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
foreach ($entry in ($userPath -split ';' | Where-Object { $_ })) {
    if (($env:Path -split ';') -notcontains $entry) { $env:Path += ';' + $entry }
}
if ([string]::IsNullOrWhiteSpace($DataDirectory)) {
    $DataDirectory = if ($env:JOBFLOW_DATA_DIR) { $env:JOBFLOW_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'JobFlow' }
}
$env:JOBFLOW_DATA_DIR = [IO.Path]::GetFullPath($DataDirectory)
$env:Services__UseWorkerBrowser = 'true'
# A process from before this Windows boot cannot still be executing a model call.
# Do not infer a reboot from a missed heartbeat (sleep and slow models are common).
$env:JOBFLOW_LAST_BOOT_UTC = $null
try {
    $operatingSystem = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
    $env:JOBFLOW_LAST_BOOT_UTC = $operatingSystem.LastBootUpTime.ToUniversalTime().ToString('O')
    # Search, Monitor, and API share this machine with Chromium. Prefer smaller
    # managed heaps on small hosts without changing system-wide or explicit settings.
    if ($operatingSystem.TotalVisibleMemorySize -le 4MB -and !$env:DOTNET_GCConserveMemory) {
        $env:DOTNET_GCConserveMemory = '5'
    }
} catch { Write-Verbose 'Windows boot time unavailable; leaving execution history unchanged.' }
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (!$dotnet -and $env:DOTNET_ROOT -and (Test-Path -LiteralPath (Join-Path $env:DOTNET_ROOT 'dotnet.exe'))) {
    $dotnet = Get-Item -LiteralPath (Join-Path $env:DOTNET_ROOT 'dotnet.exe')
}
if (!$dotnet) { throw 'Install .NET 10 SDK or set DOTNET_ROOT before starting JobFlow.' }
$dotnetPath = if ($dotnet.Source) { $dotnet.Source } else { $dotnet.FullName }
$runtimes = & $dotnetPath --list-runtimes
if ($LASTEXITCODE -ne 0 -or !($runtimes -match '^Microsoft.NETCore.App 10\.') -or !($runtimes -match '^Microsoft.AspNetCore.App 10\.')) {
    throw '.NET 10 and ASP.NET Core 10 runtimes are required.'
}
$apiDirectory = Join-Path $repo 'src/JobFlow.Api'
$workerDirectory = Join-Path $repo 'src/JobFlow.Worker'
$apiDll = Join-Path $apiDirectory 'bin/Debug/net10.0/JobFlow.Api.dll'
$workerDll = Join-Path $workerDirectory 'bin/Debug/net10.0/JobFlow.Worker.dll'
foreach ($dll in @($apiDll, $workerDll)) {
    if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Build JobFlow before starting it: missing $dll." }
}
$logDirectory = Join-Path $env:JOBFLOW_DATA_DIR 'logs'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$components = @(
    @{ Role = 'search'; Port = 5272; Dll = $workerDll; Directory = $workerDirectory },
    @{ Role = 'monitor'; Port = 5273; Dll = $workerDll; Directory = $workerDirectory },
    @{ Role = 'api'; Port = 5271; Dll = $apiDll; Directory = $apiDirectory }
)
Add-Type -AssemblyName System.Net.Http
$handler = New-Object Net.Http.HttpClientHandler
$handler.UseProxy = $false
$healthClient = New-Object Net.Http.HttpClient($handler)
$healthClient.Timeout = [TimeSpan]::FromSeconds(3)
$healthClient.DefaultRequestHeaders.Add('X-JobFlow-Client', 'local-ui')
try {
    if ($Restart) {
        $servicePids = @(Get-CimInstance Win32_Service -Filter "State = 'Running'" | Select-Object -ExpandProperty ProcessId)
        $running = foreach ($component in $components) {
            $ownerIds = @(Get-NetTCPConnection -LocalPort $component.Port -State Listen -ErrorAction SilentlyContinue |
                Select-Object -ExpandProperty OwningProcess -Unique)
            foreach ($ownerId in $ownerIds) {
                $process = Get-CimInstance Win32_Process -Filter "ProcessId = $ownerId"
                $legacyDll = 'bin/Debug/net10\.0/' + [regex]::Escape([IO.Path]::GetFileName($component.Dll))
                $command = $process.CommandLine -replace '\\', '/'
                $absoluteDll = [regex]::Escape($component.Dll.Replace('\', '/'))
                if ($ownerId -in $servicePids -or $process.Name -ne 'dotnet.exe' -or
                    $command -notmatch ('(?:^|[\s"])' + "(?:$absoluteDll|$legacyDll)" + '(?=["\s]|$)') -or
                    ($component.Role -ne 'api' -and $command -notmatch ('--ServiceRole\s+' + $component.Role + '(?:\s|$)'))) {
                    throw "Port $($component.Port) belongs to an unknown process or Windows service (PID $ownerId). Nothing was stopped."
                }
                @{ Component = $component; Process = Get-Process -Id $ownerId -ErrorAction Stop }
            }
        }
        foreach ($entry in $running) {
            $component = $entry.Component
            $process = $entry.Process
            if ($component.Role -eq 'api') {
                Stop-Process -InputObject $process
            } else {
                $response = $healthClient.PostAsync("http://127.0.0.1:$($component.Port)/shutdown", $null).GetAwaiter().GetResult()
                try { $response.EnsureSuccessStatusCode() | Out-Null } finally { $response.Dispose() }
            }
            if (!$process.WaitForExit(45000)) { throw "JobFlow $($component.Role) did not stop. Retry after it finishes." }
        }
    }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
    foreach ($component in $components) {
        if (Get-NetTCPConnection -LocalPort $component.Port -State Listen -ErrorAction SilentlyContinue) { continue }
        $role = $component.Role
        $arguments = @('"' + $component.Dll + '"')
        if ($role -ne 'api') { $arguments += @('--ServiceRole', $role) }
        Start-Process -FilePath $dotnetPath -ArgumentList $arguments -WorkingDirectory $component.Directory -WindowStyle Hidden -RedirectStandardOutput (Join-Path $logDirectory "$role-$stamp.log") -RedirectStandardError (Join-Path $logDirectory "$role-$stamp.error.log") | Out-Null
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    do {
        try {
            $status = $healthClient.GetStringAsync('http://127.0.0.1:5271/api/status').GetAwaiter().GetResult() | ConvertFrom-Json
            $search = $healthClient.GetStringAsync('http://127.0.0.1:5272/health').GetAwaiter().GetResult() | ConvertFrom-Json
            $monitor = $healthClient.GetStringAsync('http://127.0.0.1:5273/health').GetAwaiter().GetResult() | ConvertFrom-Json
            if ($null -ne $status.profiles -and $search.role -eq 'search' -and $monitor.role -eq 'monitor') {
                if ($WindowsNotifications) {
                    $notifier = Join-Path $PSScriptRoot 'windows-notifications.ps1'
                    Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -WindowStyle Hidden -ArgumentList @(
                        '-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $notifier + '"'))
                }
                Write-Output 'JobFlow API, Search and Monitor are ready. Open http://127.0.0.1:5271 or the server LAN address.'
                return
            }
        } catch { }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "JobFlow did not become ready. Check logs in $logDirectory."
} finally { $healthClient.Dispose() }
