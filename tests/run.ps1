# Builds and runs the unit tests (tests\Tests.cs). Run it without administrator rights; nothing on the PC is changed.
#   .\tests\run.ps1
# Needs: Visual Studio 2019+/Build Tools (Roslyn csc), .NET Framework 4.8.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot; $out = "$root\build\tests"
New-Item -ItemType Directory -Force $out | Out-Null
$csc = Get-ChildItem "${env:ProgramFiles}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe", "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe" -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) { throw "Roslyn csc.exe not found (install Visual Studio or the Build Tools with the .NET desktop workload)." }
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$sources = @(Get-ChildItem "$root\src\*.cs" | ForEach-Object FullName) + "$root\tests\Tests.cs"
& $csc /nologo /target:exe /platform:anycpu /optimize+ /langversion:7.3 /warn:0 /define:TESTS /main:AX210WatchClaude.TestProgram /out:"$out\AX210_WatchClaude.Tests.exe" `
    /r:"$fw\System.dll" /r:"$fw\System.Core.dll" /r:"$fw\System.Windows.Forms.dll" /r:"$fw\System.Drawing.dll" /r:"$fw\System.Web.Extensions.dll" /r:"$fw\System.ServiceProcess.dll" $sources
if ($LASTEXITCODE -ne 0) { throw "Test build failed." }
& "$out\AX210_WatchClaude.Tests.exe"
exit $LASTEXITCODE
