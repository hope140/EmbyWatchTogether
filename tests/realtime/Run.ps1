# Requires a Release build of EmbyWatchTogether.Tests and PowerShell 7 on .NET 10+.
param([string]$Root = (Resolve-Path "$PSScriptRoot/../../..").Path)
$ErrorActionPreference = 'Stop'
$bin = "$PSScriptRoot/../EmbyWatchTogether.Tests/bin/Release/net10.0"
Get-ChildItem -LiteralPath $bin -Filter '*.dll' | Where-Object Name -Match '^(Moq|Castle|MediaBrowser|Emby|xunit)' |
    ForEach-Object { [void][Reflection.Assembly]::LoadFrom($_.FullName) }

function New-PlaybackProbe($kind, $socket) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    if ($kind -eq 'PC') {
        $info.FileName = (Get-Command node).Source
        $arguments = @("$PSScriptRoot/pc.cjs", "$Root/EmbyPCClient/source/personal-playback/ewt-realtime-v1/ewt-realtime-client.js")
    } else {
        $info.FileName = (Get-Command python).Source
        $arguments = @('-B', '-u', "$PSScriptRoot/etlp.py", "$Root/embyToLocalPlayer")
    }
    foreach ($arg in $arguments + @($socket.DeviceId)) { $info.ArgumentList.Add($arg) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    return @{ socket=$socket; child=[Diagnostics.Process]::Start($info); offset=0 }
}

function Step-PlaybackProbe($probe, $op = 'tick') {
    $frames = @()
    while ($probe.offset -lt $probe.socket.Sent.Count) {
        $frame = $probe.socket.Sent[$probe.offset++]
        $frames += @{MessageType=$frame.MessageType; Data=$frame.Data}
    }
    $inputFrame = @{op=$op; frames=$frames; now=$room.Now; position=180000; items=@('ep2','ep3','ep4')}
    $probe.child.StandardInput.WriteLine(($inputFrame | ConvertTo-Json -Depth 10 -Compress))
    $read = $probe.child.StandardOutput.ReadLineAsync()
    if (!$read.Wait(10000) -or !$read.Result) { throw "Missing client output for $op" }
    $reply = ConvertFrom-Json -InputObject $read.Result
    foreach ($f in $reply.sent) {
        $body = ConvertFrom-Json -InputObject $f.Data
        Write-Verbose "$($probe.socket.DeviceId) $($f.MessageType) $($body.action) $($body.itemId) seq=$($body.seq) media=$($body.mediaRev) applied=$($body.appliedRev) phase=$($body.phase)"
        if ($f.Data -isnot [string] -or !$f.MessageType.StartsWith('WatchTogetherV2')) { throw "Bad wire envelope" }
        [void]$room.Wire($probe.socket,$f.MessageType.Substring('WatchTogetherV2'.Length),$f.Data).GetAwaiter().GetResult()
    }
    $probe.reply = $reply
}

function Assert-PlaybackPair($item, $position) {
    foreach ($probe in $clients) {
        $s = $probe.reply
        $last = $probe.socket.Last
        if ($s.item -ne $item -or $s.pos -ne $position -or !$s.paused -or $last.ItemId -ne $item -or
            $last.AnchorMs -ne $position -or $last.Hold -or !$room.Sync.IsRoomRealtimeActive($room.Room.Id)) {
            throw "$primary/$peer expected paused $item@$position, got $($s.item)@$($s.pos), target=$($last.ItemId) rev=$($last.Rev) hold=$($last.Hold) reason=$($last.Reason)"
        }
    }
}

foreach ($primary in 'PC','ETLP') {
    foreach ($peer in 'PC','ETLP') {
        $room = [Emby.Plugins.WatchTogether.Tests.RealtimeSyncCoordinatorTests+Pair]::new($true,$false)
        $clients = @()
        try {
            $clients += New-PlaybackProbe $primary $room.A
            $clients += New-PlaybackProbe $peer $room.B
            foreach ($c in $clients) { Step-PlaybackProbe $c 'open' }
            foreach ($op in @('tick','seek','select')) {
                if ($op -eq 'seek') { Step-PlaybackProbe $clients[1] $op }
                if ($op -eq 'select') { Step-PlaybackProbe $clients[0] $op }
                for ($i=0; $i -lt 10; $i++) {
                    $room.Now += 100
                    foreach ($c in $clients) { Step-PlaybackProbe $c }
                }
                switch ($op) {
                    'tick' { Assert-PlaybackPair 'ep1' 120000 }
                    'seek' { Assert-PlaybackPair 'ep1' 180000 }
                    'select' { Assert-PlaybackPair 'ep4' 0 }
                }
            }
            # Freeze the virtual clock so the only pause comes from the buffer hold.
            foreach ($op in 'play','wait','recover') {
                Step-PlaybackProbe $clients[1] $op
                for ($i = 0; $i -lt 4; $i++) {
                    foreach ($c in $clients) { Step-PlaybackProbe $c }
                }
                $waiting = $op -eq 'wait'
                if ($clients[1].reply.paused -or $clients[0].reply.paused -ne $waiting -or
                    ($room.B.Last.Hold -eq 'buffering') -ne $waiting -or !$room.Sync.IsRoomRealtimeActive($room.Room.Id)) {
                    throw "$primary/$peer unexpected playback during $op"
                }
            }
            Write-Output "$primary -> $peer PASS (bind, peer seek, rapid selection, buffer hold and recovery)"
        } finally {
            foreach ($probe in $clients) {
                $probe.child.StandardInput.Close()
                if (!$probe.child.WaitForExit(3000)) { $probe.child.Kill() }
                $probe.child.Dispose()
            }
            $room.Dispose()
        }
    }
}
