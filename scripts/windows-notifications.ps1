param([uri]$ServerUrl = 'http://127.0.0.1:5271')

$ErrorActionPreference = 'Stop'
if (!$ServerUrl.IsAbsoluteUri -or $ServerUrl.Scheme -notin @('http','https') -or
    !$ServerUrl.Host -or $ServerUrl.UserInfo -or $ServerUrl.Query -or $ServerUrl.Fragment -or $ServerUrl.AbsolutePath -ne '/') {
    throw 'Use the JobFlow server address without a path, query, or credentials.'
}
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, System.Net.Http

$baseUrl = $ServerUrl.GetLeftPart([UriPartial]::Authority)
$stateDirectory = Join-Path $env:LOCALAPPDATA 'JobFlow'
$stateName = 'windows-notifications'
if ($baseUrl -ne 'http://127.0.0.1:5271') {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $stateName += '-' + [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($baseUrl))).Replace('-', '').Substring(0, 16) }
    finally { $sha.Dispose() }
}
$cursorFile = Join-Path $stateDirectory "$stateName.cursor"
$errorFile = Join-Path $stateDirectory "$stateName.error.log"
$firstStart = [DateTime]::UtcNow
$script:cursor = 0L
$script:openUrl = "$baseUrl/#notifications"
$mutex = [Threading.Mutex]::new($false, "Local\JobFlow.$stateName")
try { $ownsMutex = $mutex.WaitOne(0) }
catch [Threading.AbandonedMutexException] { $ownsMutex = $true }
if (!$ownsMutex) { $mutex.Dispose(); return }

$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(3)
$icon = [Windows.Forms.NotifyIcon]::new()
$icon.Icon = [Drawing.SystemIcons]::Information
$icon.Text = 'JobFlow'
$menu = [Windows.Forms.ContextMenuStrip]::new()
$script:closing = $false

function Show-JobFlowBalloon($title, $message) {
    $icon.ShowBalloonTip(7000, $title, $message, [Windows.Forms.ToolTipIcon]::Info)
}

function Read-JobFlowFeed {
    $page = $http.GetStringAsync("$baseUrl/api/notifications/feed?after=$script:cursor&limit=100").GetAwaiter().GetResult() | ConvertFrom-Json
    $events = @($page.events | Where-Object {
        $_.eventType -in @('WorkflowFinished','IntegrationFinished','Rejection','Invitation') -and
        ($resuming -or ([DateTimeOffset]::Parse($_.createdAt, [cultureinfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeUniversal).UtcDateTime -ge $firstStart))
    })
    if ($events.Count) {
        $script:openUrl = "$baseUrl/#notifications"
        $lines = foreach ($event in $events) {
            switch ($event.eventType) {
                'Invitation' { 'Приглашение на собеседование'; break }
                'Rejection' { 'Получен отказ'; break }
                default {
                    $status = switch ($event.runStatus) {
                        'Succeeded' { 'завершён' }
                        'NeedsAttention' { 'завершён, нужна проверка' }
                        'Failed' { 'завершён с ошибкой' }
                        'Cancelled' { 'отменён' }
                        'Interrupted' { 'прерван' }
                        default { 'завершён' }
                    }
                    $name = $event.title -replace '^(Мониторинг|Поиск):\s*',''
                    "$name — $status"
                }
            }
        }
        if ($events.Count -eq 1 -and $events[0].feedbackId) {
            $script:openUrl = "$baseUrl/#feedback?record=$($events[0].feedbackId)&action=message"
        }
        $message = (($lines | Group-Object | ForEach-Object {
            if ($_.Count -gt 1) { "$($_.Name) ($($_.Count))" } else { $_.Name }
        }) -join "`n")
        if ($message.Length -gt 240) { $message = $message.Substring(0, 237) + '...' }
        Show-JobFlowBalloon 'JobFlow' $message
    }
    if ($page.nextCursor -le $script:cursor) { return $false }
    if ($resuming -or !$page.hasMore -or $events.Count) {
        [IO.File]::WriteAllText($cursorFile + '.tmp', [string]$page.nextCursor)
        if ([IO.File]::Exists($cursorFile)) {
            [IO.File]::Replace($cursorFile + '.tmp', $cursorFile, $cursorFile + '.bak')
        } else {
            [IO.File]::Move($cursorFile + '.tmp', $cursorFile)
        }
        $script:resuming = $true
    }
    $script:cursor = [long]$page.nextCursor
    return ($page.hasMore -and !$events.Count)
    # Give Windows time to display this batch before requesting the next page.
    $timer.Interval = 15000
}

try {
    New-Item -ItemType Directory -Path $stateDirectory -Force | Out-Null
    $resuming = (Test-Path -LiteralPath $cursorFile) -and
        [long]::TryParse((Get-Content -LiteralPath $cursorFile -Raw), [ref]$script:cursor)
    if ($script:cursor -lt 0) { $script:cursor = 0L; $resuming = $false }
    $null = $menu.Items.Add('Открыть уведомления', $null, { Start-Process "$baseUrl/#notifications" })
    $null = $menu.Items.Add('Проверить уведомления', $null, { Show-JobFlowBalloon 'JobFlow' 'Уведомления Windows работают.' })
    $null = $menu.Items.Add('Закрыть значок JobFlow', $null, { $script:closing = $true })
    $icon.ContextMenuStrip = $menu
    $icon.add_BalloonTipClicked({ Start-Process $script:openUrl })
    $icon.Visible = $true
    $nextPoll = [DateTime]::UtcNow
    while (!$script:closing) {
        [Windows.Forms.Application]::DoEvents()
        if ([DateTime]::UtcNow -ge $nextPoll) {
            $delay = 15
            try { if (Read-JobFlowFeed) { $delay = 1 } }
            catch { [IO.File]::WriteAllText($errorFile, $_.ToString()) }
            $nextPoll = [DateTime]::UtcNow.AddSeconds($delay)
        }
        Start-Sleep -Milliseconds 200
    }
} catch {
    [IO.File]::WriteAllText($errorFile, $_.ToString())
    throw
} finally {
    $icon.Dispose()
    $menu.Dispose()
    $http.Dispose()
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}
