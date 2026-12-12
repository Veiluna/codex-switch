param([switch]$Live, [switch]$WithJunction, [switch]$LiveFallback)

$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot -Parent
$temporary = Join-Path $PSScriptRoot ('.tmp-release-check-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temporary)
try {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $exe = Join-Path $temporary 'ReleaseCheckTests.exe'
    $version = Join-Path $temporary 'AssemblyInfo.cs'
    '[assembly: System.Reflection.AssemblyVersion("0.4.9.123")]' | Set-Content -LiteralPath $version -Encoding ASCII
    $arguments = @('/nologo','/langversion:5','/codepage:65001','/warnaserror+',('/out:' + $exe))
    $arguments += @($version, (Join-Path $project 'src\Desktop\ReleaseCheck.cs'),
        (Join-Path $project 'src\Desktop\ReleaseDownloader.cs'), (Join-Path $PSScriptRoot 'ReleaseCheckTests.cs'))
    & $compiler $arguments
    if ($LASTEXITCODE -ne 0) { throw 'Release check compilation failed.' }
    $cacheParent = Join-Path $temporary 'update fixtures'
    [void][IO.Directory]::CreateDirectory($cacheParent)
    $testArguments = @(Join-Path $cacheParent 'update cache')
    $junction = $null
    try {
        if ($WithJunction) {
            $linkTarget = Join-Path $temporary 'junction-target'
            [void][IO.Directory]::CreateDirectory($linkTarget)
            $junctionPath = Join-Path $temporary 'junction'
            $null = New-Item -ItemType Junction -Path $junctionPath -Target $linkTarget
            $junction = $junctionPath
            $testArguments += $junction
        }
        & $exe @testArguments
        if ($LASTEXITCODE -ne 0) { throw 'Release check tests failed.' }
        if ($junction -and [IO.Directory]::GetFileSystemEntries($linkTarget).Length -ne 0) { throw 'Test followed the junction.' }
    } finally {
        if ($junction) { [IO.Directory]::Delete($junction) }
    }
    if ($Live) {
        & $exe --live (Join-Path $temporary 'live-updates')
        if ($LASTEXITCODE -ne 0) { throw 'GitHub release smoke test failed.' }
    }
    if ($LiveFallback) {
        & $exe --live-fallback (Join-Path $temporary 'live-fallback')
        if ($LASTEXITCODE -ne 0) { throw 'GitHub public fallback smoke test failed.' }
    }
} finally {
    $resolvedTemporary = [IO.Path]::GetFullPath($temporary)
    $expectedParent = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') + '\'
    if ($resolvedTemporary.StartsWith($expectedParent, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolvedTemporary).StartsWith('.tmp-release-check-')) {
        Remove-Item -LiteralPath $resolvedTemporary -Recurse -Force
    }
}
