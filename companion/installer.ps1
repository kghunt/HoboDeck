# Makes the Windows installer, an .msi for one user that needs no admin rights, with only what comes with Windows.
# build.ps1 -Zip runs this. The .msi holds plain files and a list of what to do with them; Windows itself does the installing.
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = ([Version](Get-Item $Exe).VersionInfo.FileVersion).ToString(3)
$Out = [IO.Path]::GetFullPath($Out)

$files = @($Exe) + @(Get-ChildItem "$PSScriptRoot\lib" -Filter *.dll | ForEach-Object FullName) + "$root\LICENSE.txt", "$PSScriptRoot\lib\THIRD-PARTY-NOTICES.txt"
$work = Join-Path ([IO.Path]::GetTempPath()) "hobodeck-msi-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null

# Inside the cabinet each file is named by its key in the File table, in the same order.
$ddf = @('.OPTION EXPLICIT', '.Set CabinetNameTemplate=files.cab', ".Set DiskDirectoryTemplate=`"$work`"", '.Set Cabinet=on', '.Set Compress=on',
         '.Set CompressionType=LZX', '.Set CompressionMemory=21', '.Set MaxDiskSize=0', ".Set RptFileName=`"$work\setup.rpt`"", ".Set InfFileName=`"$work\setup.inf`"")
foreach ($f in $files) { $ddf += "`"$f`" $(Split-Path $f -Leaf)" }
[IO.File]::WriteAllLines("$work\files.ddf", $ddf, [Text.Encoding]::Default)
& "$env:windir\System32\makecab.exe" /F "$work\files.ddf" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makecab failed' }

$installer = New-Object -ComObject WindowsInstaller.Installer
function Invoke-Com($o, $kind, $name, $with) { , $o.GetType().InvokeMember($name, $kind, $null, $o, $with) }
if (Test-Path $Out) { Remove-Item $Out }
$db = Invoke-Com $installer InvokeMethod OpenDatabase @($Out, 3)

function Add-Row([string]$sql, [object[]]$values, [string]$stream) {
    $view = Invoke-Com $db InvokeMethod OpenView @($sql)
    $count = $values.Count + [int][bool]$stream
    if ($count) {
        $r = Invoke-Com $installer InvokeMethod CreateRecord @($count)
        for ($i = 0; $i -lt $values.Count; $i++) {
            $v = $values[$i]
            if ($v -is [int]) { Invoke-Com $r SetProperty IntegerData @(($i + 1), $v) | Out-Null }
            elseif ($null -ne $v) { Invoke-Com $r SetProperty StringData @(($i + 1), [string]$v) | Out-Null }
        }
        if ($stream) { Invoke-Com $r InvokeMethod SetStream @($count, $stream) | Out-Null }
        Invoke-Com $view InvokeMethod Execute @($r) | Out-Null
    } else { Invoke-Com $view InvokeMethod Execute $null | Out-Null }
    Invoke-Com $view InvokeMethod Close $null | Out-Null
}
# A table, its columns with their types, how many of them are its key, and its rows.
function Add-Table([string]$name, [string[]]$columns, [int]$keys, [object[]]$rows) {
    $names = $columns | ForEach-Object { '`' + $_.Split(' ')[0] + '`' }
    $made = $columns | ForEach-Object { '`' + $_.Split(' ')[0] + '` ' + $_.Substring($_.IndexOf(' ') + 1) }
    Add-Row ('CREATE TABLE `' + $name + '` (' + ($made -join ', ') + ' PRIMARY KEY ' + (($names | Select-Object -First $keys) -join ', ') + ')') @()
    foreach ($row in $rows) { Add-Row ('INSERT INTO `' + $name + '` (' + ($names -join ', ') + ') VALUES (' + ((@('?') * $columns.Count) -join ', ') + ')') $row }
}
$id = 'CHAR(72) NOT NULL'; $text = 'CHAR(255)'; $int = 'SHORT'; $long = 'LONG'

Add-Table Property @("Property $id", 'Value LONGCHAR NOT NULL LOCALIZABLE') 1 @(
    @('ProductCode', "{$([Guid]::NewGuid().ToString().ToUpper())}"), @('ProductName', 'HoboDeck'), @('ProductVersion', $version), @('Manufacturer', 'Karl Hunt'), @('ProductLanguage', '1033'),
    @('UpgradeCode', '{6B0D4C0E-7A53-4E0B-9C6F-3F1D2B8A9E47}'),   # never change this: it is how a new version finds the old one
    @('LIMITUI', '1'),                                              # Windows' own small progress window
    @('REINSTALLMODE', 'amus'), @('SecureCustomProperties', 'OLDVERSIONS'),
    @('ARPPRODUCTICON', 'HoboDeck.ico'), @('ARPNOMODIFY', '1'), @('ARPNOREPAIR', '1'),
    @('ARPURLINFOABOUT', 'https://github.com/kghunt/HoboDeck'), @('ARPCOMMENTS', 'Touchscreen deck for your PC'))
Add-Table Directory @("Directory $id", 'Directory_Parent CHAR(72)', "DefaultDir $text NOT NULL LOCALIZABLE") 1 @(
    @('TARGETDIR', $null, 'SourceDir'), @('LocalAppDataFolder', 'TARGETDIR', '.'), @('ProgramsFolder', 'LocalAppDataFolder', 'Programs'),
    @('INSTALLDIR', 'ProgramsFolder', 'HoboDeck'), @('ProgramMenuFolder', 'TARGETDIR', '.'))
Add-Table Component @("Component $id", 'ComponentId CHAR(38)', "Directory_ $id", "Attributes $int NOT NULL", "Condition $text", 'KeyPath CHAR(72)') 1 @(
    , @('App', '{D2A5F2E1-5B0C-4E55-8E55-0C7B9A6E1F24}', 'INSTALLDIR', 260, $null, 'InstallDir'))   # 64-bit, known by its registry value
Add-Table Feature @('Feature CHAR(38) NOT NULL', 'Feature_Parent CHAR(38)', 'Title CHAR(64) LOCALIZABLE', "Description $text LOCALIZABLE", "Display $int", "Level $int NOT NULL", 'Directory_ CHAR(72)', "Attributes $int NOT NULL") 1 @(
    , @('Main', $null, 'HoboDeck', $null, 1, 1, 'INSTALLDIR', 0))
Add-Table FeatureComponents @('Feature_ CHAR(38) NOT NULL', "Component_ $id") 2 @(, @('Main', 'App'))
$n = 0
$rows = foreach ($f in $files) {
    $n++
    $leaf = Split-Path $f -Leaf
    $v = (Get-Item $f).VersionInfo
    $number = if ($v.FileVersion) { "$($v.FileMajorPart).$($v.FileMinorPart).$($v.FileBuildPart).$($v.FilePrivatePart)" } else { $null }
    , @($leaf, 'App', "HD$('{0:00}' -f $n)$([IO.Path]::GetExtension($leaf).ToUpper())|$leaf", [int](Get-Item $f).Length, $number, $null, 16384, $n)
}
Add-Table File @("File $id", "Component_ $id", "FileName $text NOT NULL LOCALIZABLE", "FileSize $long NOT NULL", "Version CHAR(72)", 'Language CHAR(20)', "Attributes $int", "Sequence $int NOT NULL") 1 $rows
Add-Table Media @("DiskId $int NOT NULL", "LastSequence $int NOT NULL", 'DiskPrompt CHAR(64) LOCALIZABLE', "Cabinet $text", 'VolumeLabel CHAR(32)', 'Source CHAR(72)') 1 @(, @(1, $n, $null, '#files.cab', $null, $null))
Add-Table Registry @("Registry $id", "Root $int NOT NULL", "Key $text NOT NULL LOCALIZABLE", "Name $text LOCALIZABLE", 'Value LONGCHAR LOCALIZABLE', "Component_ $id") 1 @(
    , @('InstallDir', 1, 'Software\HoboDeck', 'InstallDir', '[INSTALLDIR]', 'App'))
Add-Table Shortcut @("Shortcut $id", "Directory_ $id", "Name $text NOT NULL LOCALIZABLE", "Component_ $id", "Target CHAR(72) NOT NULL", "Arguments $text", "Description $text LOCALIZABLE", "Hotkey $int", 'Icon_ CHAR(72)', "IconIndex $int", "ShowCmd $int", 'WkDir CHAR(72)') 1 @(
    , @('StartMenu', 'ProgramMenuFolder', 'HoboDeck', 'App', '[INSTALLDIR]HoboDeck.exe', $null, "Set up your deck's tiles and settings", $null, $null, $null, $null, 'INSTALLDIR'))
Add-Table Upgrade @('UpgradeCode CHAR(38) NOT NULL', 'VersionMin CHAR(20)', 'VersionMax CHAR(20)', 'Language CHAR(255)', "Attributes $long NOT NULL", "Remove $text", "ActionProperty $id") 5 @(
    , @('{6B0D4C0E-7A53-4E0B-9C6F-3F1D2B8A9E47}', '0.0.0', $null, $null, 256, $null, 'OLDVERSIONS'))
# Where it was installed before, so that a new version goes to the same place and can close the old one.
Add-Table AppSearch @("Property $id", "Signature_ $id") 2 @(, @('OLDDIR', 'OldDir'))
Add-Table RegLocator @("Signature_ $id", "Root $int NOT NULL", "Key $text NOT NULL", "Name $text", "Type $int") 1 @(, @('OldDir', 1, 'Software\HoboDeck', 'InstallDir', 18))
Add-Table Signature @("Signature $id", "FileName $text NOT NULL", 'MinVersion CHAR(20)', 'MaxVersion CHAR(20)', "MinSize $long", "MaxSize $long", "MinDate $long", "MaxDate $long", "Languages $text") 1 @()
Add-Table CustomAction @("Action $id", "Type $int NOT NULL", 'Source CHAR(72)', "Target $text") 1 @(
    @('SameFolder', 51, 'INSTALLDIR', '[OLDDIR]'), @('OldExe', 51, 'OLDEXE', '[OLDDIR]HoboDeck.exe'), @('ListFolder', 51, 'ARPINSTALLLOCATION', '[INSTALLDIR]'),
    @('CloseOld', 114, 'OLDEXE', '--quit'), @('TidyUp', 114, 'OLDEXE', '--uninstall'), @('Start', 210, 'HoboDeck.exe', '--installed'))
Add-Table InstallExecuteSequence @("Action $id", "Condition $text", "Sequence $int") 1 @(
    @('FindRelatedProducts', $null, 25), @('AppSearch', $null, 50), @('SameFolder', 'OLDDIR AND NOT INSTALLDIR', 60), @('OldExe', 'OLDDIR', 70),
    @('CostInitialize', $null, 800), @('FileCost', $null, 900), @('CostFinalize', $null, 1000), @('ListFolder', $null, 1010), @('MigrateFeatureStates', $null, 1200),
    @('CloseOld', 'OLDDIR AND NOT REMOVE', 1300), @('TidyUp', 'OLDDIR AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE', 1310),
    @('InstallValidate', $null, 1400), @('RemoveExistingProducts', $null, 1450), @('InstallInitialize', $null, 1500), @('ProcessComponents', $null, 1600),
    @('UnpublishFeatures', $null, 1800), @('RemoveRegistryValues', $null, 2600), @('RemoveShortcuts', $null, 3200), @('RemoveFiles', $null, 3500),
    @('InstallFiles', $null, 4000), @('CreateShortcuts', $null, 4500), @('WriteRegistryValues', $null, 5000), @('RegisterUser', $null, 6000), @('RegisterProduct', $null, 6100),
    @('PublishFeatures', $null, 6300), @('PublishProduct', $null, 6400), @('InstallFinalize', $null, 6600), @('Start', 'NOT REMOVE AND UILevel > 2', 6700))

Add-Row 'CREATE TABLE `Icon` (`Name` CHAR(72) NOT NULL, `Data` OBJECT NOT NULL PRIMARY KEY `Name`)' @()
Add-Row 'INSERT INTO `Icon` (`Name`, `Data`) VALUES (?, ?)' @('HoboDeck.ico') "$PSScriptRoot\HoboDeck.ico"
Add-Row 'INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)' @('files.cab') "$work\files.cab"

$info = Invoke-Com $db GetProperty SummaryInformation @(12)
$summary = @{ 1 = 1252; 2 = 'Installation Database'; 3 = 'HoboDeck'; 4 = 'Karl Hunt'; 5 = 'Installer'; 6 = "HoboDeck $version"; 7 = 'x64;1033'
              9 = "{$([Guid]::NewGuid().ToString().ToUpper())}"; 14 = 500; 15 = 10; 18 = 'HoboDeck'; 19 = 2 }   # 15: files in a cabinet, no admin rights
foreach ($k in $summary.Keys) { Invoke-Com $info SetProperty Property @($k, $summary[$k]) | Out-Null }
Invoke-Com $info InvokeMethod Persist $null | Out-Null
Invoke-Com $db InvokeMethod Commit $null | Out-Null
foreach ($o in $info, $db, $installer) { [Runtime.InteropServices.Marshal]::ReleaseComObject($o) | Out-Null }
[GC]::Collect(); [GC]::WaitForPendingFinalizers()
Remove-Item -Recurse -Force $work
"Packed $Out ($version)"
