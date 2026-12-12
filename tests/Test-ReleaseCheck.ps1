param([switch]$Live)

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
    $arguments += @($version, (Join-Path $project 'src\Desktop\ReleaseCheck.cs'), (Join-Path $PSScriptRoot 'ReleaseCheckTests.cs'))
    & $compiler $arguments
    if ($LASTEXITCODE -ne 0) { throw 'Release check compilation failed.' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw 'Release check tests failed.' }
    if ($Live) {
        & $exe --live
        if ($LASTEXITCODE -ne 0) { throw 'GitHub release smoke test failed.' }
    }
} finally {
    $resolvedTemporary = [IO.Path]::GetFullPath($temporary)
    $expectedParent = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') + '\'
    if ($resolvedTemporary.StartsWith($expectedParent, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolvedTemporary).StartsWith('.tmp-release-check-')) {
        Remove-Item -LiteralPath $resolvedTemporary -Recurse -Force
    }
}
