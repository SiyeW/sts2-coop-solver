function Build-SearchHost([string]$Source,[string]$Destination) {
    $toolchain = Get-ChildItem 'C:/Program Files/Microsoft Visual Studio/2022/*/VC/Tools/MSVC/*/bin/Hostx64/x64/cl.exe' |
        Select-Object -First 1
    if (!$toolchain) { throw 'The x64 Visual C++ toolchain is required to build the search host.' }
    $sdk = Get-ChildItem 'C:/Program Files (x86)/Windows Kits/10/Include' -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um/Windows.h') } |
        Sort-Object Name -Descending | Select-Object -First 1
    if (!$sdk) { throw 'The Windows SDK is required to build the search host.' }
    $msvc = (Resolve-Path (Join-Path $toolchain.DirectoryName '../../..')).Path
    $sdkLib = Join-Path $sdk.Parent.Parent.FullName "Lib/$($sdk.Name)"
    $out = Split-Path -Parent $Destination
    [void][IO.Directory]::CreateDirectory($out)
    $arguments = @('/nologo','/O2','/W3','/MT','/DUNICODE','/D_UNICODE',
        "/I$msvc/include","/I$($sdk.FullName)/um","/I$($sdk.FullName)/shared","/I$($sdk.FullName)/ucrt",
        "/Fo$out/SearchHost.obj","/Fe$Destination",$Source,'/link','/SUBSYSTEM:CONSOLE',
        "/LIBPATH:$msvc/lib/x64","/LIBPATH:$sdkLib/um/x64","/LIBPATH:$sdkLib/ucrt/x64")
    & $toolchain.FullName @arguments
    if ($LASTEXITCODE -ne 0) { throw 'CoopSolver search host build failed.' }
}
