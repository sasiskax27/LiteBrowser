# Checks that PowerShell scripts parse in Windows PowerShell 5.1 (powershell.exe).
# 5.1 reads files without a BOM in the ANSI code page: Cyrillic letters then turn into
# characters that PowerShell treats as quotes, and the script fails before it starts.
# Run with: powershell -NoProfile -ExecutionPolicy Bypass -File tools\check-ps51.ps1
# Keep this file ASCII-only.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$files = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1' | ForEach-Object { $_.FullName })

# The update script lives inside Updater.cs and is written to disk by the app the same way
$src = [IO.File]::ReadAllText((Join-Path $root 'Updater.cs'), [Text.Encoding]::UTF8)
$open = 'const string ApplyUpdateScript = @"'
$i = $src.IndexOf($open)
if ($i -lt 0) { throw 'ApplyUpdateScript not found in Updater.cs' }
$i += $open.Length
$j = $src.IndexOf('";', $i)
$apply = Join-Path $env:TEMP ('lb-apply-update-check-' + $PID + '.ps1')
[IO.File]::WriteAllText($apply, $src.Substring($i, $j - $i).Replace('""', '"'), (New-Object Text.UTF8Encoding $true))
$files += $apply
if ($src -notmatch 'WriteAllTextAsync\(scriptPath, ApplyUpdateScript, new System\.Text\.UTF8Encoding\(true\)\)') {
    Write-Output 'FAIL Updater.cs: apply-update.ps1 must be written as UTF-8 with BOM'
    $failedBom = $true
}

$failed = 0
try {
    foreach ($f in $files) {
        $errs = $null
        $null = [System.Management.Automation.Language.Parser]::ParseFile($f, [ref]$null, [ref]$errs)
        $bytes = [IO.File]::ReadAllBytes($f)
        $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
        $nonAscii = @($bytes | Where-Object { $_ -gt 127 }).Count
        $name = Split-Path $f -Leaf
        if ($errs.Count -gt 0) {
            $failed++
            Write-Output ("FAIL {0}: {1} parse error(s), first at line {2}: {3}" -f $name, $errs.Count, $errs[0].Extent.StartLineNumber, $errs[0].Message)
        }
        elseif ($nonAscii -gt 0 -and -not $hasBom) {
            $failed++
            Write-Output ("FAIL {0}: non-ASCII text without a UTF-8 BOM" -f $name)
        }
        else { Write-Output ("OK   {0}" -f $name) }
    }
}
finally { Remove-Item -LiteralPath $apply -ErrorAction SilentlyContinue }
if ($failed -gt 0 -or $failedBom) { exit 1 }
