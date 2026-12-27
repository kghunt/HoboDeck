# Builds HoboDeck.exe, with the compiled firmware inside, using the C# compiler that ships with Windows.
# Compile the sketch to ..\build first. -OutDir builds somewhere else, -Zip also makes the release's zip and installer.
param([string]$OutDir = $PSScriptRoot, [switch]$Zip)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$build = Join-Path $root 'build'

# The flash image without the empty space after the app.
$merged = [IO.File]::ReadAllBytes("$build\HoboDeck.ino.merged.bin")
$used = 0x10000 + (Get-Item "$build\HoboDeck.ino.bin").Length
$image = New-Object byte[] $used
[Array]::Copy($merged, $image, $used)
[IO.File]::WriteAllBytes("$build\firmware.bin", $image)

# Windows' own descriptions of its media controls, for the Now playing tile.
$winrt = 'Media', 'Foundation', 'Storage' | ForEach-Object { "/r:$env:windir\System32\WinMetadata\Windows.$_.winmd" }
$facade = Get-ChildItem "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\*\System.Runtime.dll" | Select-Object -First 1

& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:winexe /optimize+ /platform:x64 "/out:$OutDir\HoboDeck.exe" `
    $winrt "/r:$($facade.FullName)" /r:System.Management.dll /r:System.Security.dll /r:System.Web.Extensions.dll `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll "/r:$PSScriptRoot\lib\LibreHardwareMonitorLib.dll" `
    "/resource:$build\firmware.bin,firmware.bin" "/resource:$root\README.md,README.md" "/resource:$PSScriptRoot\HoboDeck.ico,HoboDeck.ico" "/win32icon:$PSScriptRoot\HoboDeck.ico" `
    "$PSScriptRoot\Program.cs" "$PSScriptRoot\Discord.cs" "$PSScriptRoot\Audio.cs" "$PSScriptRoot\Flasher.cs" "$PSScriptRoot\Tiles.cs" "$PSScriptRoot\CpuTemp.cs" "$PSScriptRoot\Extras.cs" "$PSScriptRoot\Updater.cs" "$PSScriptRoot\Theme.cs" "$PSScriptRoot\Sounds.cs" "$PSScriptRoot\SoundTrim.cs" "$PSScriptRoot\Lights.cs" "$PSScriptRoot\Packs.cs" "$PSScriptRoot\Smart.cs" "$PSScriptRoot\Recorder.cs" "$PSScriptRoot\Picker.cs" "$PSScriptRoot\Settings.cs" "$PSScriptRoot\Obs.cs" "$PSScriptRoot\Mixer.cs" "$PSScriptRoot\CallPage.cs" "$PSScriptRoot\Decks.cs" "$PSScriptRoot\Wifi.cs" "$PSScriptRoot\Icons.cs" "$PSScriptRoot\Pictures.cs" "$PSScriptRoot\Services.cs" "$PSScriptRoot\Calendar.cs" "$PSScriptRoot\Pages.cs" "$PSScriptRoot\Connections.cs" "$PSScriptRoot\Help.cs" "$PSScriptRoot\Steam.cs" "$PSScriptRoot\Epic.cs" "$PSScriptRoot\GameServer.cs" "$PSScriptRoot\GameData.cs" "$PSScriptRoot\Fps.cs" "$PSScriptRoot\Install.cs" "$PSScriptRoot\Cards.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
# LibreHardwareMonitor and the DLLs it needs go beside the exe (see lib\THIRD-PARTY-NOTICES.txt).
$libs = Get-ChildItem "$PSScriptRoot\lib" -Filter *.dll
foreach ($l in $libs) {
    $to = Join-Path $OutDir $l.Name
    if (-not (Test-Path $to) -or (Get-FileHash $to).Hash -ne (Get-FileHash $l.FullName).Hash) { Copy-Item $l.FullName $to -Force }
}
"Built $OutDir\HoboDeck.exe"

if ($Zip) {
    # Only these files: hobodeck.json and hobodeck.log are private.
    New-Item -ItemType Directory -Force "$root\release" | Out-Null
    # A virus scan can hold a brand-new exe open for a moment, so try more than once.
    foreach ($try in 1..10) {
        try {
            Compress-Archive -Force -Path (@("$OutDir\HoboDeck.exe", "$root\README.md", "$root\LICENSE.txt", "$PSScriptRoot\lib\THIRD-PARTY-NOTICES.txt") + $libs.FullName) -DestinationPath "$root\release\HoboDeck.zip" -ErrorAction Stop
            break
        } catch { if ($try -eq 10) { throw }; Start-Sleep 1 }
    }
    "Packed $root\release\HoboDeck.zip"
    & "$PSScriptRoot\installer.ps1" -Exe "$OutDir\HoboDeck.exe" -Out "$root\release\HoboDeck-Setup.msi"
}
