<#
.SYNOPSIS
    Regenerates the README demo: renders the scripted walkthrough with the real
    renderer and encodes it as an optimized GIF, plus PNG stills.

.DESCRIPTION
    Needs the .NET 8 SDK and ffmpeg on PATH (winget install Gyan.FFmpeg).
    Output: WinIsland\demo\winisland-demo.gif and WinIsland\demo\screens\*.png
#>
$ErrorActionPreference = "Stop"
$root  = $PSScriptRoot
$demo  = Join-Path $root "WinIsland\demo"
$tmp   = Join-Path ([IO.Path]::GetTempPath()) "winisland-demo"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

dotnet build "$root\WinIsland\WinIsland.csproj" -c Release | Out-Null
if ($LASTEXITCODE -ne 0) { throw "build failed" }
$exe = Get-ChildItem -Recurse "$root\WinIsland\bin\x64\Release" -Filter WinIsland.exe | Select-Object -First 1

$video = Join-Path $tmp "demo.mkv"
& $exe.FullName --demo $video (Join-Path $demo "assets") (Join-Path $demo "screens") | Out-Host

# Two-pass palette GIF: a palette tuned to the frames, then dithering that only
# redraws the rectangles that change (keeps the file small).
$palette = Join-Path $tmp "palette.png"
$filters = "fps=20,scale=720:-1:flags=lanczos"
ffmpeg -y -loglevel error -i $video -vf "$filters,palettegen=max_colors=192:stats_mode=diff" $palette
ffmpeg -y -loglevel error -i $video -i $palette -lavfi "$filters [x]; [x][1:v] paletteuse=dither=sierra2_4a:diff_mode=rectangle" `
    (Join-Path $demo "winisland-demo.gif")
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed" }

Get-Item (Join-Path $demo "winisland-demo.gif") | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
