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
    return @{ socket=$socket; child=[Diagnostics.Process]::Start($info); offset=0
        actions=[Collections.Generic.List[string]]::new() }
}

function Step-PlaybackProbe($probe, $op = 'tick', [long]$position = 180000) {
    $frames = @()
    while ($probe.offset -lt $probe.socket.Sent.Count) {
        $frame = $probe.socket.Sent[$probe.offset++]
        $frames += @{MessageType=$frame.MessageType; Data=$frame.Data}
    }
    $inputFrame = @{op=$op; frames=$frames; now=$room.Now; position=$position; items=@('ep2','ep3','ep4')}
    $probe.child.StandardInput.WriteLine(($inputFrame | ConvertTo-Json -Depth 10 -Compress))
    $read = $probe.child.StandardOutput.ReadLineAsync()
    if (!$read.Wait(10000) -or !$read.Result) { throw "Missing client output for $op" }
    $reply = ConvertFrom-Json -InputObject $read.Result
    foreach ($f in $reply.sent) {
        $body = ConvertFrom-Json -InputObject $f.Data
        Write-Verbose "$($probe.socket.DeviceId) $($f.MessageType) $($body.action) $($body.itemId) seq=$($body.seq) media=$($body.mediaRev) applied=$($body.appliedRev) phase=$($body.phase)"
        if ($f.Data -isnot [string] -or !$f.MessageType.StartsWith('WatchTogetherV2')) { throw "Bad wire envelope" }
        if ($f.MessageType -eq 'WatchTogetherV2Intent') { $probe.actions.Add($body.action) }
        if ($f.MessageType -eq 'WatchTogetherV2Report') { $probe.report = $body }
        [void]$room.Wire($probe.socket,$f.MessageType.Substring('WatchTogetherV2'.Length),$f.Data).GetAwaiter().GetResult()
    }
    $probe.reply = $reply
}

function Step-PlaybackPair([int]$count, [int]$ms = 0) {
    for ($i = 0; $i -lt $count; $i++) {
        $room.Now += $ms
        foreach ($c in $clients) { Step-PlaybackProbe $c }
    }
}

function Assert-PlaybackPair($item, $position) {
    foreach ($probe in $clients) {
        $s = $probe.reply
        $last = $probe.socket.Last
        if ($probe.report.phase -ne 'ready' -or $probe.report.appliedRev -ne $last.Rev -or
            $s.item -ne $item -or $s.pos -ne $position -or !$s.paused -or $last.ItemId -ne $item -or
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
                Step-PlaybackPair 10 100
                switch ($op) {
                    'tick' { Assert-PlaybackPair 'ep1' 120000 }
                    'seek' {
                        Assert-PlaybackPair 'ep1' 180000
                        # A new local drag is visible before each preceding reply is consumed.
                        foreach ($pos in 45000,225000,70000) { Step-PlaybackProbe $clients[1] 'seek' $pos }
                        Step-PlaybackPair 6 100
                        Assert-PlaybackPair 'ep1' 70000
                    }
                    'select' { Assert-PlaybackPair 'ep4' 0 }
                }
            }
            # Freeze the virtual clock so the only pause comes from the buffer hold.
            foreach ($op in 'play','wait','recover') {
                Step-PlaybackProbe $clients[1] $op
                Step-PlaybackPair 4
                $waiting = $op -eq 'wait'
                if ($clients[1].reply.paused -or $clients[0].reply.paused -ne $waiting -or
                    ($room.B.Last.Hold -eq 'buffering') -ne $waiting -or !$room.Sync.IsRoomRealtimeActive($room.Room.Id)) {
                    throw "$primary/$peer unexpected playback during $op"
                }
            }
            # With a moving clock, an eight-second cache wait must not advance
            # the timeline or undo a pause made on the buffering device.
            Step-PlaybackPair 12 250
            Step-PlaybackProbe $clients[1] 'wait'
            Step-PlaybackPair 4
            Step-PlaybackPair 32 250
            if (!$clients[0].reply.paused -or $clients[1].reply.paused -or
                $room.B.Last.Hold -ne 'buffering' -or $room.B.Last.AnchorMs -ne 3000) {
                throw "$primary/$peer failed to freeze at the cache boundary"
            }
            Step-PlaybackProbe $clients[1] 'pause'
            Step-PlaybackPair 4
            Step-PlaybackProbe $clients[1] 'recover'
            Step-PlaybackPair 6 100
            Assert-PlaybackPair 'ep4' 3000
            if (($clients[0].actions -join ',') -ne 'select,select,select' -or
                ($clients[1].actions -join ',') -ne 'seek,seek,seek,seek,play,pause') {
                throw "$primary/$peer missing user action or unexpected control echo"
            }
            # Stop before the primary processes any of the selection replies.
            Step-PlaybackProbe $clients[0] 'select'
            Step-PlaybackProbe $clients[0] 'stop'
            Step-PlaybackPair 3 100
            if ($room.Sync.IsRoomRealtimeActive($room.Room.Id) -or $room.B.Last.Reason -ne 'playback_stopped' -or
                !$room.B.Last.Pause -or $room.A.Last.Pause -or @($clients[0].actions -eq 'stop').Count -ne 1) {
                throw "$primary/$peer did not release the stopped selection"
            }
            Write-Output "$primary -> $peer PASS (bind, rapid seeks and selection, cache recovery, user pause and stop)"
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
