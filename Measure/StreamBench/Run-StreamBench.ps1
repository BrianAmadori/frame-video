# Runs the whole warm-SSD bench unattended: imports and bakes the videos, builds the Mono and IL2CPP players,
# plays each video with the cache on and off, and runs the heap probe in both players.
# Every result and log lands in Results\<time>\. Run Setup-StreamBench.ps1 once first.
# -HeapOnly builds the players and runs only the heap probe, for both videos.
# -HeapDiagnoseOnly does the same with -heapDiagnose.
param(
    [string]$Unity = 'C:\Program Files\Unity\Hub\Editor\2021.3.24f1\Editor\Unity.exe',
    [int]$Repeats = 3,
    [switch]$SkipIl2cpp,
    [switch]$HeapOnly,
    [switch]$HeapDiagnoseOnly
)

$ErrorActionPreference = 'Stop'
$project = $PSScriptRoot
$results = Join-Path $project ("Results\" + (Get-Date -Format 'yyyyMMdd-HHmm'))
New-Item -ItemType Directory -Force $results | Out-Null
$status = Join-Path $results 'status.txt'

function Write-Status([string]$line)
{
    $stamped = "$(Get-Date -Format 'HH:mm:ss') $line"
    Add-Content $status $stamped
    Write-Host $stamped
}

# Keeps the PC awake until this script ends: ES_CONTINUOUS | ES_SYSTEM_REQUIRED.
Add-Type -Namespace Bench -Name Power -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);'
[Bench.Power]::SetThreadExecutionState([uint32]'0x80000001') | Out-Null

function Invoke-UnityBuild([string]$method, [string]$name)
{
    Write-Status "build $name started"
    $log = Join-Path $results "build-$name.log"
    $process = Start-Process $Unity -ArgumentList @('-batchmode', '-projectPath', "`"$project`"", '-executeMethod', $method, '-logFile', "`"$log`"") -PassThru
    if (-not $process.WaitForExit(90 * 60 * 1000))
    {
        $process.Kill()
        Write-Status "build $name TIMEOUT"
        return $false
    }

    Write-Status "build $name exit $($process.ExitCode)"
    return $process.ExitCode -eq 0
}

function Invoke-Player([string]$exe, [string]$label, [string[]]$extra)
{
    $folder = Split-Path $exe
    Remove-Item (Join-Path $folder "bench-$label.*") -ErrorAction SilentlyContinue

    $arguments = @('-benchLabel', $label, '-screen-width', '1280', '-screen-height', '720', '-logFile', "`"$(Join-Path $results "player-$label.log")`"") + $extra
    $process = Start-Process $exe -ArgumentList $arguments -PassThru
    if (-not $process.WaitForExit(5 * 60 * 1000))
    {
        $process.Kill()
        Write-Status "run $label TIMEOUT"
        return
    }

    $written = Get-ChildItem (Join-Path $folder "bench-$label.*") -ErrorAction SilentlyContinue
    foreach ($file in $written)
        { Move-Item $file.FullName $results -Force }

    Write-Status "run $label exit $($process.ExitCode), $($written.Count) files"
}

function Invoke-Runs([string]$exe, [string]$backend)
{
    if ($HeapDiagnoseOnly)
    {
        foreach ($video in 'ember', 'sunrise')
            { Invoke-Player $exe "heap-diagnose-$backend-$video" @('-video', $video, '-heapDiagnose') }

        return
    }

    if ($HeapOnly)
    {
        foreach ($video in 'ember', 'sunrise')
            { Invoke-Player $exe "heap-$backend-$video" @('-video', $video, '-heapProbe') }

        return
    }

    foreach ($video in 'ember', 'sunrise')
    {
        # The first run of each pair warms the OS file cache. Every run after it is warm.
        Invoke-Player $exe "warmup-$backend-$video" @('-video', $video)

        for ($i = 1; $i -le $Repeats; $i++)
        {
            Invoke-Player $exe "ssd-warm-$backend-$video-cache-r$i" @('-video', $video)
            Invoke-Player $exe "ssd-warm-$backend-$video-nocache-r$i" @('-video', $video, '-cacheLimit', '0')
        }

        Invoke-Player $exe "heap-$backend-$video" @('-video', $video, '-heapProbe')
    }
}

Write-Status "started, results in $results"

try
{
    if (Invoke-UnityBuild 'StreamBenchSetup.Build' 'mono')
        { Invoke-Runs (Join-Path $project 'Build\StreamBench.exe') 'mono' }

    if (-not $SkipIl2cpp)
    {
        if (Invoke-UnityBuild 'StreamBenchSetup.BuildIl2cpp' 'il2cpp')
        {
            $exe = Join-Path $project 'Build-il2cpp\StreamBench.exe'
            $probe = if ($HeapDiagnoseOnly) { @('heap-diagnose', '-heapDiagnose') } else { @('heap', '-heapProbe') }
            foreach ($video in 'ember', 'sunrise')
                { Invoke-Player $exe "$($probe[0])-il2cpp-$video" @('-video', $video, $probe[1]) }
        }
    }
}
catch
{
    Write-Status "FAILED: $_"
}
finally
{
    [Bench.Power]::SetThreadExecutionState([uint32]'0x80000000') | Out-Null
    Write-Status 'DONE'
}
