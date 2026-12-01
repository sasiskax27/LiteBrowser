using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LiteBrowser;

sealed record ReleaseInfo(Version Version, string Tag, string Notes, string PageUrl, string AssetUrl, long Size, bool BundledRuntime);
sealed record UpdateHandoff(string InstallDirectory, string PackageDirectory, string ExecutableName, string TargetExecutableName, int ParentProcessId);

/// <summary>Обновляет exe и WebView2 Runtime в сборках со встроенным движком.</summary>
static class Updater
{
    public const string Repo = "sasiskax27/LiteBrowser";
    /// <summary>Часть имени ZIP со встроенным движком. В 3.9.2 было «-with-webview2-», но у 3.9.2 сломан скрипт
    /// установки обновления — новое имя, чтобы 3.9.2 не предлагал такое обновление (браузер закрылся бы и не обновился).</summary>
    public const string BundleMarker = "-webview2-bundle-";
    public static Version Current => Version.Parse(AppEnv.Version.Count(c => c == '.') == 0 ? AppEnv.Version + ".0" : AppEnv.Version);

    /// <summary>Полная версия (без .NET) или компактная, чтобы сохранить текущий вариант сборки.</summary>
    public static bool IsSelfContained => !RuntimeEnvironment.GetRuntimeDirectory().Contains(@"\dotnet\shared\", StringComparison.OrdinalIgnoreCase);

    static HttpClient Http()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LiteBrowser-Updater/" + AppEnv.Version);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    public static async Task<ReleaseInfo?> CheckAsync()
    {
        using var http = Http();
        var json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v) || v <= Current) return null;
        // Архив со встроенным движком (сотни мегабайт) нужен, только если браузер им реально пользуется.
        // Если в системе есть WebView2, он и работает — тогда хватит обычного exe.
        bool bundled = AppEnv.UsesBundledRuntime;
        string want = bundled ? BundleMarker : IsSelfContained ? "-full" : "-small";
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            if (bundled ? !name.Contains(want, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        : !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !name.Contains(want, StringComparison.OrdinalIgnoreCase)) continue;
            if (!url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase)) continue;
            return new ReleaseInfo(v, tag, root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                root.GetProperty("html_url").GetString() ?? "", url, a.GetProperty("size").GetInt64(), bundled);
        }
        return null;
    }

    /// <summary>Скачивает выбранный файл релиза и подготавливает обновление.</summary>
    public static async Task InstallAsync(ReleaseInfo r, IProgress<double>? progress)
    {
        if (r.BundledRuntime) { await StageBundledUpdateAsync(r, progress); return; }
        await InstallExecutableAsync(r, progress);
    }

    static async Task DownloadAsync(ReleaseInfo r, string path, IProgress<double>? progress)
    {
        using var http = Http();
        http.Timeout = TimeSpan.FromMinutes(15);
        using var resp = await http.GetAsync(r.AssetUrl, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        if (resp.RequestMessage?.RequestUri?.Scheme != "https") throw new InvalidOperationException("Загрузка не по HTTPS — отменено");
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = File.Create(path);
        var buf = new byte[81920];
        long got = 0;
        int n;
        while ((n = await src.ReadAsync(buf)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n));
            got += n;
            if (r.Size > 0) progress?.Report((double)got / r.Size);
        }
        if (r.Size > 0 && got != r.Size) throw new InvalidDataException("Файл скачался не полностью");
    }

    static async Task InstallExecutableAsync(ReleaseInfo r, IProgress<double>? progress)
    {
        var exe = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(exe)!;
        var tmp = Path.Combine(dir, "LiteBrowser.new");
        await DownloadAsync(r, tmp, progress);
        CheckPe(tmp);
        var old = Path.ChangeExtension(exe, ".old");
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        File.Move(tmp, exe);
    }

    static async Task StageBundledUpdateAsync(ReleaseInfo r, IProgress<double>? progress)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить папку LiteBrowser.");
        var installDir = Path.GetDirectoryName(exe)!;
        var work = Path.Combine(Path.GetTempPath(), "LiteBrowser-update-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(work, "package");
        Directory.CreateDirectory(package);
        bool handedOff = false;
        try
        {
            var archive = Path.Combine(work, "update.zip");
            await DownloadAsync(r, archive, progress);
            ZipFile.ExtractToDirectory(archive, package);
            string executableName = IsSelfContained ? "LiteBrowser-full.exe" : "LiteBrowser-small.exe";
            if (!File.Exists(Path.Combine(package, executableName)) ||
                !File.Exists(Path.Combine(package, "WebView2Runtime", "msedgewebview2.exe")) ||
                !File.Exists(Path.Combine(package, "WebView2RuntimeVersion.txt")))
                throw new InvalidDataException("В обновлении нет браузера или WebView2 Runtime.");
            CheckPe(Path.Combine(package, executableName));

            string scriptPath = Path.Combine(work, "apply-update.ps1");
            string configPath = Path.Combine(work, "update.json");
            // Windows PowerShell 5.1 читает файлы без BOM в кодировке ANSI: русские буквы становятся «кавычками»
            // и скрипт не запускается. Поэтому — UTF-8 с BOM (проверяется в tools/check-ps51.ps1).
            await File.WriteAllTextAsync(scriptPath, ApplyUpdateScript, new System.Text.UTF8Encoding(true));
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new UpdateHandoff(installDir, package, executableName, Path.GetFileName(exe), Environment.ProcessId)));

            string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(scriptPath);
            start.ArgumentList.Add("-ConfigPath");
            start.ArgumentList.Add(configPath);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить завершение обновления.");
            handedOff = true;
        }
        finally
        {
            if (!handedOff && Directory.Exists(work))
                try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    static void CheckPe(string path)
    {
        using var fs = File.OpenRead(path);
        if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new InvalidDataException("Скачанный файл — не программа");
    }

    // Перед заменой Fixed Version Runtime процесс WebView2 должен завершиться.
    // Пути и имя exe читаются из JSON и не подставляются в текст PowerShell-скрипта.
    const string ApplyUpdateScript = @"
param([Parameter(Mandatory = $true)][string]$ConfigPath)
$ErrorActionPreference = 'Stop'
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$install = [IO.Path]::GetFullPath([string]$cfg.InstallDirectory)
$package = [IO.Path]::GetFullPath([string]$cfg.PackageDirectory)
$tempPrefix = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') + '\'
if (-not $package.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Update package is outside the temp folder.' }
if ($cfg.ExecutableName -notin @('LiteBrowser-small.exe','LiteBrowser-full.exe')) { throw 'Unexpected update executable.' }
if ($cfg.TargetExecutableName -notin @('LiteBrowser.exe','LiteBrowser-small.exe','LiteBrowser-full.exe')) { throw 'Unexpected install executable.' }
$exe = Join-Path $install $cfg.TargetExecutableName
$newExe = Join-Path $package $cfg.ExecutableName
$runtime = Join-Path $install 'WebView2Runtime'
$newRuntime = Join-Path $package 'WebView2Runtime'
$oldRuntime = Join-Path $install ('WebView2Runtime.old-' + [guid]::NewGuid().ToString('N'))
$oldExe = Join-Path $install ($cfg.TargetExecutableName + '.old-' + [guid]::NewGuid().ToString('N'))
$movedRuntime = $false
$movedExe = $false
try {
  for ($i = 0; $i -lt 180; $i++) {
    if (-not (Get-Process -Id ([int]$cfg.ParentProcessId) -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Seconds 1
  }
  if (Get-Process -Id ([int]$cfg.ParentProcessId) -ErrorAction SilentlyContinue) { throw 'LiteBrowser did not close in time.' }
  Start-Sleep -Seconds 2
  Move-Item -LiteralPath $runtime -Destination $oldRuntime
  $movedRuntime = $true
  Move-Item -LiteralPath $newRuntime -Destination $runtime
  Move-Item -LiteralPath $exe -Destination $oldExe
  $movedExe = $true
  Move-Item -LiteralPath $newExe -Destination $exe
  Start-Process -FilePath $exe -ArgumentList '--restore' -WorkingDirectory $install
}
catch {
  try {
    if ($movedExe -and (Test-Path -LiteralPath $oldExe)) {
      if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
      Move-Item -LiteralPath $oldExe -Destination $exe
    }
    if ($movedRuntime -and (Test-Path -LiteralPath $oldRuntime)) {
      if (Test-Path -LiteralPath $runtime) { Remove-Item -LiteralPath $runtime -Recurse -Force }
      Move-Item -LiteralPath $oldRuntime -Destination $runtime
    }
    if (-not (Get-Process -Id ([int]$cfg.ParentProcessId) -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath $exe)) { Start-Process -FilePath $exe -ArgumentList '--restore' -WorkingDirectory $install }
  } catch { }
  try { Add-Type -AssemblyName System.Windows.Forms; [Windows.Forms.MessageBox]::Show('Не удалось обновить LiteBrowser. Запущена предыдущая версия.', 'LiteBrowser') | Out-Null } catch { }
  throw
}
finally {
  if (Test-Path -LiteralPath $oldRuntime) { try { Remove-Item -LiteralPath $oldRuntime -Recurse -Force -ErrorAction SilentlyContinue } catch { } }
  if (Test-Path -LiteralPath $oldExe) { try { Remove-Item -LiteralPath $oldExe -Force -ErrorAction SilentlyContinue } catch { } }
  if (Test-Path -LiteralPath $package) { try { Remove-Item -LiteralPath $package -Recurse -Force -ErrorAction SilentlyContinue } catch { } }
  $work = Split-Path -Parent $ConfigPath
  $archive = Join-Path $work 'update.zip'
  if (Test-Path -LiteralPath $archive) { try { Remove-Item -LiteralPath $archive -Force -ErrorAction SilentlyContinue } catch { } }
  $work = Split-Path -Parent $ConfigPath
  if ($work.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) { try { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue } catch { } }
}
";
}