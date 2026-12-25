# Run in PowerShell 7 after restoring both projects. No school credentials or network needed.
param([string]$Baseline = (Join-Path $PSScriptRoot '../../JLUiCourse-baseline'))
$ErrorActionPreference = 'Stop'
$current = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$control = (Resolve-Path $Baseline).Path
if ($control -eq $current) { throw 'Use separate working trees.' }
$test = 'iCourse.Tests/Services/OfflineComparisonTests.cs'
$source = Join-Path $current $test
$target = Join-Path $control $test
if (!(Test-Path $target)) { Copy-Item -LiteralPath $source -Destination $target }
if ((Get-FileHash $source).Hash -ne (Get-FileHash $target).Hash) {
    throw 'Different simulation code in baseline. Check the files before continuing.'
}
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    foreach ($root in @($control, $current)) {
        $project = Join-Path $root 'iCourse.Tests/iCourse.Tests.csproj'
        $env:TEMP = $env:TMP = (New-Item -ItemType Directory -Force -Path (Join-Path $root 'iCourse.Tests/obj/offline-temp')).FullName
        Write-Host ('=== ' + (Split-Path $root -Leaf) + ' ===')
        dotnet test $project -c Release --no-restore -p:RuntimeIdentifiers=win-x64 --filter 'FullyQualifiedName~OfflineComparisonTests' --logger 'console;verbosity=detailed'
        if ($LASTEXITCODE -ne 0) { throw 'Offline comparison failed.' }
    }
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}
