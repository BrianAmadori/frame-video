# Copies the bench's two videos in from the game checkout, with their .meta files, so their GUIDs and build paths stay the same.
# Each copy loops. The game's own files stay untouched.
param(
    [Parameter(Mandatory = $true)]
    [string]$Game
)

$ErrorActionPreference = 'Stop'

$videos = @(
    @{ Source = 'Assets\Game\IntrigueEngine\GameCore_Feedback\UI_SecretFeedback\Destroy\Ember\Images.mp4'; Name = 'Ember.mp4' },
    @{ Source = 'Assets\Game\IntrigueEngine\GameCore_Cutscenes\Shots\Prefabs\_Props\Shot_Sunrise\sunrise1.mp4'; Name = 'Sunrise.mp4' }
)

$target = Join-Path $PSScriptRoot 'Assets\Videos'
New-Item -ItemType Directory -Force $target | Out-Null

foreach ($video in $videos)
{
    $source = Join-Path $Game $video.Source
    $destination = Join-Path $target $video.Name

    Copy-Item $source $destination -Force

    # The .meta keeps the GUID and the Frame Video importer. wrap: 1 is Loop.
    $meta = (Get-Content "$source.meta" -Raw) -replace '(?m)^(\s*)wrap: \d+', '${1}wrap: 1'
    [System.IO.File]::WriteAllText("$destination.meta", $meta)

    Write-Host "Copied $($video.Name)"
}
