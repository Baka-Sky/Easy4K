param(
    [int]$RefreshSec = 2,
    [string]$TrainLog = 'cycle_train.log',
    [string]$TeacherLog = 'cycle_teacher.log',
    [string]$FeedLog = 'feed.log'
)

$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$OutputEncoding = [Text.Encoding]::UTF8

$srv      = '\\home.baka233.top\D$'
$logs     = "$srv\sfdp-ai\siamese\logs"
$gpuFile  = "$logs\gpu_watch.txt"
$feedFile = "$logs\$FeedLog"

$EPOCH_ROWS = 5
$EVENT_ROWS = 4
$RAW_ROWS   = 3

$events = New-Object System.Collections.ArrayList
$seenEpochs = 0
$seeded = $false
$posOk = $true
$W = 99
$H = 45

function Read-Lines([string]$p, [int]$tail) {
    if (-not (Test-Path $p)) { return @() }
    try {
        $fs = [IO.File]::Open($p, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        $sr = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
        $txt = $sr.ReadToEnd()
        $sr.Close(); $fs.Close()
        $all = @($txt -split "`r?`n" | Where-Object { $_.Trim() -ne '' })
        if ($all.Count -le $tail) { return $all }
        return $all[($all.Count - $tail)..($all.Count - 1)]
    } catch { return @() }
}

function Get-Size {
    try {
        $script:W = [Math]::Max(70, [Console]::WindowWidth) - 1
        $script:H = [Console]::WindowHeight
    } catch { $script:W = 99; $script:H = 45 }
}

Get-Size
Clear-Host

function New-Row([string]$t, [string]$c) { return [pscustomobject]@{ T = $t; C = $c } }

function Draw([object[]]$rows) {
    $max = $script:H - 1
    if ($max -lt 10) { $max = 10 }
    if (-not $script:posOk) { Clear-Host }
    for ($i = 0; $i -lt $max; $i++) {
        $t = ''
        $c = 'Gray'
        if ($i -lt $rows.Count) { $t = $rows[$i].T; $c = $rows[$i].C }
        if ($t.Length -gt $script:W) { $t = $t.Substring(0, $script:W) } else { $t = $t.PadRight($script:W) }
        if ($script:posOk) {
            try { [Console]::SetCursorPosition(0, $i) }
            catch {
                $script:posOk = $false
                Clear-Host
                Write-Host $t -ForegroundColor $c -NoNewline
                continue
            }
            Write-Host $t -ForegroundColor $c -NoNewline
        }
        elseif ($i -lt $rows.Count) {
            if ($i -gt 0) { Write-Host "`n" -NoNewline }
            Write-Host $t -ForegroundColor $c -NoNewline
        }
    }
}

while ($true) {
    $now = Get-Date
    Get-Size

    $gpu = Read-Lines $gpuFile 40
    $ts = ''
    $g = $null
    $procs = @()
    foreach ($l in $gpu) {
        if ($l -like 'TS=*') { $ts = $l.Substring(3) }
        elseif ($l -like 'GPU=*') { $g = $l.Substring(4) }
        elseif ($l -like 'PROC=*') { $procs += $l.Substring(5) }
    }

    $tl = Read-Lines (Join-Path $logs $TrainLog) 300
    $epochs = @()
    foreach ($l in $tl) {
        if ($l -match '"epoch"') { try { $epochs += ($l | ConvertFrom-Json) } catch {} }
    }
    $best = $null
    foreach ($e in $epochs) {
        if ($null -eq $best -or [double]$e.mae -lt [double]$best.mae) { $best = $e }
    }

    $th = Read-Lines (Join-Path $logs $TeacherLog) 600
    $tp = $null
    $teacherTotal = 0
    foreach ($l in $th) {
        if ($l -match 'DIRS\s+(\d+)\s+TODO\s+(\d+)') { $teacherTotal = [int]$Matches[2] }
        if ($l -match 'PROGRESS\s+(\d+)\s*/\s*(\d+)') {
            $tp = [pscustomobject]@{ Done = [int]$Matches[1]; Total = [int]$Matches[2] }
        }
    }

    $feed = Read-Lines $feedFile 120
    $okCount = @($feed | Where-Object { $_ -like 'OK *' }).Count

    if (-not $seeded -and $epochs.Count -gt 0) {
        $seenEpochs = $epochs.Count
        $seeded = $true
        [void]$events.Add(("[{0}] monitor attached, {1} epoch(s) in log" -f $now.ToString('HH:mm:ss'), $epochs.Count))
    } elseif ($seeded -and $epochs.Count -gt $seenEpochs) {
        for ($i = $seenEpochs; $i -lt $epochs.Count; $i++) {
            $e = $epochs[$i]
            [void]$events.Add(("[{0}] epoch {1} done  mae {2}  acc {3:N2}%  {4}s" -f `
                $now.ToString('HH:mm:ss'), $e.epoch, $e.mae, ([double]$e.acc * 100), [int]$e.sec))
        }
        $seenEpochs = $epochs.Count
        while ($events.Count -gt 30) { $events.RemoveAt(0) }
    }

    $R = New-Object System.Collections.ArrayList
    $sep = "=" * $script:W

    [void]$R.Add((New-Row $sep 'DarkCyan'))
    [void]$R.Add((New-Row "  Easy4K SFDP - Siamese NET AI   |   PIPELINE MONITOR" 'Cyan'))
    [void]$R.Add((New-Row ("  now {0}   gpu sample {1}   refresh {2}s   [Ctrl+C to exit]" -f $now.ToString('yyyy-MM-dd HH:mm:ss'), $ts, $RefreshSec) 'DarkGray'))
    [void]$R.Add((New-Row $sep 'DarkCyan'))
    [void]$R.Add((New-Row '' 'Gray'))

    [void]$R.Add((New-Row ' CUDA / GPU' 'Yellow'))
    if ($g) {
        $f = $g -split ','
        if ($f.Count -ge 9) {
            $utilV = $f[0].Trim()
            $col = if ([int]$utilV -ge 50) { 'Green' } else { 'DarkYellow' }
            [void]$R.Add((New-Row ("   P106-100   util {0,3}%   VRAM {1}/{2} MiB   temp {3}C   power {4}/{5} W   fan {6}%" -f `
                $utilV, $f[1].Trim(), $f[2].Trim(), $f[3].Trim(), $f[4].Trim(), $f[5].Trim(), $f[6].Trim()) $col))
            [void]$R.Add((New-Row ("              SM {0} MHz   MEM {1} MHz" -f $f[7].Trim(), $f[8].Trim()) 'DarkGray'))
        } else {
            [void]$R.Add((New-Row "   $g" 'DarkYellow'))
            [void]$R.Add((New-Row '' 'Gray'))
        }
    } else {
        [void]$R.Add((New-Row '   waiting for gpu_watch.txt ...' 'DarkYellow'))
        [void]$R.Add((New-Row '' 'Gray'))
    }
    $py = @($procs | Where-Object { $_ -match 'python' })
    if ($py.Count -eq 0) { [void]$R.Add((New-Row '   compute: (no python on GPU)' 'DarkGray')) }
    else { [void]$R.Add((New-Row ("   compute: " + ($py[0] -replace ',\s*\[N/A\]', '')) 'DarkGray')) }

    [void]$R.Add((New-Row '' 'Gray'))
    [void]$R.Add((New-Row ' TRAINING' 'Yellow'))
    [void]$R.Add((New-Row ("   epochs in log {0}   last {1}" -f $epochs.Count, $(if ($epochs.Count) { "mae " + $epochs[-1].mae + " / acc " + ("{0:N2}%" -f ([double]$epochs[-1].acc * 100)) } else { '-' })) 'Gray'))
    if ($best) {
        [void]$R.Add((New-Row ("   best  epoch {0}   mae {1}   acc {2:N2}%" -f $best.epoch, $best.mae, ([double]$best.acc * 100)) 'Green'))
    } else {
        [void]$R.Add((New-Row '   best  -' 'DarkGray'))
    }

    $tail = $epochs.Count
    if ($tail -gt $EPOCH_ROWS) { $tail = $EPOCH_ROWS }
    $start = $epochs.Count - $tail
    for ($i = 0; $i -lt $EPOCH_ROWS; $i++) {
        if ($i -lt $tail) {
            $e = $epochs[$start + $i]
            [void]$R.Add((New-Row ("   ep {0,3}  loss {1,-8} mae {2,-8} acc {3,6:N2}%  {4,5}s" -f `
                $e.epoch, $e.loss, $e.mae, ([double]$e.acc * 100), [int]$e.sec) 'Gray'))
        } else { [void]$R.Add((New-Row '' 'Gray')) }
    }

    [void]$R.Add((New-Row '' 'Gray'))
    [void]$R.Add((New-Row ' TEACHER (labeling, CPU only)' 'Yellow'))
    if ($tp) {
        $pct = 100.0 * $tp.Done / [Math]::Max(1, $tp.Total)
        [void]$R.Add((New-Row ("   {0} / {1}   {2:N1}%" -f $tp.Done, $tp.Total, $pct) 'Gray'))
        $barLen = [Math]::Min(40, $script:W - 8)
        $filled = [int]($pct / 100 * $barLen)
        [void]$R.Add((New-Row ("   [" + ("#" * $filled) + ("." * ($barLen - $filled)) + "]") 'DarkCyan'))
    } else {
        [void]$R.Add((New-Row ("   {0}" -f $(if ($teacherTotal -gt 0) { "TODO $teacherTotal clips" } else { 'idle / no progress line' })) 'DarkYellow'))
        [void]$R.Add((New-Row '' 'Gray'))
    }

    [void]$R.Add((New-Row '' 'Gray'))
    [void]$R.Add((New-Row ' DOWNLOAD (bilibili, <=48 Mbps)' 'Yellow'))
    [void]$R.Add((New-Row ("   {0}" -f $(if ($feed.Count) { $feed[-1] } else { 'waiting...' })) 'Gray'))
    [void]$R.Add((New-Row ("   recent OK lines: {0}" -f $okCount) 'DarkGray'))

    [void]$R.Add((New-Row '' 'Gray'))
    [void]$R.Add((New-Row ' EVENT STREAM' 'Yellow'))
    if ($events.Count -eq 0) { [void]$R.Add((New-Row '   waiting...' 'DarkGray')) }
    else {
        $evTail = $events.Count
        if ($evTail -gt $EVENT_ROWS) { $evTail = $EVENT_ROWS }
        $evStart = $events.Count - $evTail
        for ($i = 0; $i -lt $EVENT_ROWS; $i++) {
            if ($i -lt $evTail) { [void]$R.Add((New-Row ("   " + $events[$evStart + $i]) 'DarkGray')) }
            else { [void]$R.Add((New-Row '' 'Gray')) }
        }
    }

    [void]$R.Add((New-Row '' 'Gray'))
    [void]$R.Add((New-Row ' RAW TRAIN LOG' 'Yellow'))
    $rawTail = $tl.Count
    if ($rawTail -gt $RAW_ROWS) { $rawTail = $RAW_ROWS }
    $rawStart = $tl.Count - $rawTail
    for ($i = 0; $i -lt $RAW_ROWS; $i++) {
        if ($i -lt $rawTail) {
            $l = $tl[$rawStart + $i]
            $s = if ($l.Length -gt $script:W - 5) { $l.Substring(0, $script:W - 5) + '...' } else { $l }
            [void]$R.Add((New-Row ("   " + $s) 'DarkGray'))
        } else { [void]$R.Add((New-Row '' 'Gray')) }
    }

    Draw $R.ToArray()
    Start-Sleep -Seconds $RefreshSec
}
