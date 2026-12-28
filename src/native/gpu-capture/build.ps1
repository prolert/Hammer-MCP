param([Parameter(Mandatory = $true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'

# Keep every binary/object outside the checkout; this helper is built independently of injected adapters.
$output = [IO.Path]::GetFullPath($OutputDirectory)
$checkout = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
if ($output.Equals($checkout, [StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($checkout.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory must be outside the Hammer-MCP checkout.'
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $visualStudio) { throw 'MSVC x64 build tools were not found.' }
$version = (Get-Content (Join-Path $visualStudio 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt')).Trim()
$msvc = Join-Path $visualStudio "VC/Tools/MSVC/$version"
$kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdkVersion = Get-ChildItem (Join-Path $kits 'Include') -Directory |
    Where-Object { Test-Path (Join-Path $_.FullName 'cppwinrt/winrt/Windows.Graphics.Capture.h') } |
    Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
if (-not $sdkVersion) { throw 'A Windows SDK with C++/WinRT Windows.Graphics.Capture headers was not found.' }
New-Item -ItemType Directory -Force -Path $output | Out-Null
$compiler = Join-Path $msvc 'bin/Hostx64/x64/cl.exe'
$previousPath, $previousInclude, $previousLib = $env:PATH, $env:INCLUDE, $env:LIB
try {
    $env:PATH = (Join-Path $msvc 'bin/Hostx64/x64') + ';' + $env:PATH
    $env:INCLUDE = (@("$msvc/include") + @('ucrt', 'shared', 'um', 'winrt', 'cppwinrt' | ForEach-Object { "$kits/Include/$sdkVersion/$_" })) -join ';'
    $env:LIB = "$msvc/lib/x64;$kits/Lib/$sdkVersion/ucrt/x64;$kits/Lib/$sdkVersion/um/x64"
    $flags = @('/nologo', '/std:c++20', '/EHsc', '/MT', '/W4', '/WX', '/utf-8', '/permissive-', '/DUNICODE', '/D_UNICODE', '/DWIN32_LEAN_AND_MEAN', '/DNOMINMAX')
    & $compiler @flags "$PSScriptRoot/main.cpp" "/Fe$output/hmcp-gpu-capture.exe" "/Fo$output/main.obj" /link windowsapp.lib d3d11.lib dxgi.lib dwmapi.lib user32.lib
    if ($LASTEXITCODE -ne 0) { throw "WGC helper build failed ($LASTEXITCODE)." }
    & $compiler @flags "$PSScriptRoot/tests.cpp" "/Fe$output/hmcp-gpu-crop-tests.exe" "/Fo$output/tests.obj"
    if ($LASTEXITCODE -ne 0) { throw "WGC crop test build failed ($LASTEXITCODE)." }
    & "$output/hmcp-gpu-crop-tests.exe"
    if ($LASTEXITCODE -ne 0) { throw "WGC crop tests failed ($LASTEXITCODE)." }
    Write-Output "Built HWND-only WGC helper with MSVC $version / Windows SDK $sdkVersion at $output"
}
finally { $env:PATH, $env:INCLUDE, $env:LIB = $previousPath, $previousInclude, $previousLib }
