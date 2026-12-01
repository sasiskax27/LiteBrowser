# Собирает LiteBrowser и устанавливает его с WebView2 Runtime в %LOCALAPPDATA%\Programs\LiteBrowser.
# Права администратора не нужны.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dest = Join-Path $env:LOCALAPPDATA 'Programs\LiteBrowser'
$runtimeTarget = Join-Path $dest 'WebView2Runtime'
$runtimeWork = Join-Path $env:TEMP ('LiteBrowser-install-runtime-' + $PID)
$runtimeStage = Join-Path $runtimeWork 'WebView2Runtime'

try {
    dotnet publish "$root\LiteBrowser.csproj" -c Release -o "$root\publish" -nologo -v q
    $runtimeVersion = & (Join-Path $PSScriptRoot 'get-webview2-runtime.ps1') -Destination $runtimeStage
    if (-not (Test-Path -LiteralPath (Join-Path $runtimeStage 'msedgewebview2.exe'))) {
        throw 'WebView2 Runtime download completed without msedgewebview2.exe.'
    }

    New-Item -ItemType Directory -Force $dest | Out-Null
    if (Test-Path -LiteralPath $runtimeTarget) {
        $expected = [System.IO.Path]::GetFullPath($runtimeTarget).TrimEnd('\')
        $resolved = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $runtimeTarget).Path).TrimEnd('\')
        $destPrefix = [System.IO.Path]::GetFullPath($dest).TrimEnd('\') + '\'
        if ($resolved -ne $expected -or -not $resolved.StartsWith($destPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw 'Refusing to replace a WebView2 Runtime path outside the LiteBrowser install folder.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
    Move-Item -LiteralPath $runtimeStage -Destination $runtimeTarget
    Copy-Item "$root\publish\LiteBrowser.exe" $dest -Force
}
finally {
    $tempPrefix = [System.IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') + '\'
    $runtimeWorkFull = [System.IO.Path]::GetFullPath($runtimeWork)
    if ($runtimeWorkFull.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $runtimeWorkFull -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$exe = Join-Path $dest 'LiteBrowser.exe'
$shell = New-Object -ComObject WScript.Shell
foreach ($dir in [Environment]::GetFolderPath('DesktopDirectory'), [Environment]::GetFolderPath('Programs')) {
    $lnk = $shell.CreateShortcut((Join-Path $dir 'LiteBrowser.lnk'))
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $dest
    $lnk.Description = 'LiteBrowser — лёгкий и безопасный браузер'
    $lnk.IconLocation = "$exe,0"
    $lnk.Save()
}
"Установлено: $exe (WebView2 Runtime $runtimeVersion)"
