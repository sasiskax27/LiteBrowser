param(
    [Parameter(Mandatory = $true)]
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$destinationPath = [System.IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $destinationPath | Out-Null
$tempBase = [System.IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')
$tempPath = Join-Path $tempBase ('LiteBrowser-WebView2-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempPath | Out-Null

try {
    $catalog = Invoke-RestMethod -Uri 'https://developer.microsoft.com/microsoft-edge/api/webview2' -TimeoutSec 30
    $release = $catalog | Sort-Object { [version]$_.version } -Descending | Select-Object -First 1
    if (-not $release) { throw 'Microsoft did not return a WebView2 Runtime release.' }
    $build = $release.builds | Where-Object { $_.architecture -eq 'x64' } | Select-Object -First 1
    if (-not $build -or $build.url -notlike 'https://*.dl.delivery.mp.microsoft.com/*') {
        throw 'Microsoft did not return a trusted x64 Fixed Version Runtime URL.'
    }

    $cab = Join-Path $tempPath 'webview2-fixed.cab'
    $expanded = Join-Path $tempPath 'expanded'
    New-Item -ItemType Directory -Path $expanded | Out-Null
    Invoke-WebRequest -Uri $build.url -OutFile $cab -TimeoutSec 900
    $length = (Get-Item -LiteralPath $cab).Length
    if ($length -lt 10MB -or $length -gt 1GB) { throw "Unexpected WebView2 Runtime package size: $length bytes." }

    $expandOutput = & (Join-Path $env:SystemRoot 'System32\expand.exe') $cab '-F:*' $expanded 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Could not extract Microsoft's WebView2 Runtime CAB: $expandOutput" }
    $browser = Get-ChildItem -LiteralPath $expanded -Filter 'msedgewebview2.exe' -File -Recurse | Select-Object -First 1
    if (-not $browser) { throw 'The Microsoft WebView2 Runtime package did not contain msedgewebview2.exe.' }

    foreach ($item in Get-ChildItem -LiteralPath $browser.Directory.FullName -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $destinationPath -Recurse -Force | Out-Null
    }
    if (-not (Test-Path -LiteralPath (Join-Path $destinationPath 'msedgewebview2.exe'))) {
        throw 'The WebView2 Runtime was not copied into the destination folder.'
    }
    Write-Output $release.version
}
finally {
    $tempPrefix = $tempBase.TrimEnd('\') + '\'
    if ($tempPath.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $tempPath -Recurse -Force -ErrorAction SilentlyContinue
    }
}