using System.Net.Sockets;
using System.Diagnostics;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace LiteBrowser;

/// <summary>Общие для всех окон: папка данных, настройки и движок WebView2.</summary>
static class AppEnv
{
    public const string Version = "3.9.3";
    /// <summary>Сколько миллисекунд прошло от запуска процесса до первой загруженной страницы (0 — ещё не загрузилась).</summary>
    public static long StartupMs;
    /// <summary>
    /// Папка данных. LITEBROWSER_DATA — отдельная папка для тестов (тогда и отдельный экземпляр браузера).
    /// Портативный режим: рядом с exe есть папка «LiteBrowserData» (или файл «portable.txt») — всё хранится там, например на флешке.
    /// </summary>
    public static readonly string DataDir = Environment.GetEnvironmentVariable("LITEBROWSER_DATA") is { Length: > 0 } d ? d
        : PortableDir() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteBrowser");

    /// <summary>Работаем в портативном режиме (данные рядом с программой).</summary>
    public static bool Portable => Environment.GetEnvironmentVariable("LITEBROWSER_DATA") is not { Length: > 0 } && PortableDir() != null;

    static string? PortableDir()
    {
        try
        {
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (exeDir == null) return null;
            var dir = Path.Combine(exeDir, "LiteBrowserData");
            if (Directory.Exists(dir)) return dir;
            if (File.Exists(Path.Combine(exeDir, "portable.txt"))) { Directory.CreateDirectory(dir); return dir; }
        }
        catch { }
        return null;
    }

    /// <summary>Свой экземпляр для тестовой и для портативной папки: портативный браузер не мешает установленному.</summary>
    public static string InstanceName
    {
        get
        {
            string? own = Environment.GetEnvironmentVariable("LITEBROWSER_DATA") is { Length: > 0 } d2 ? d2 : PortableDir();
            return "LiteBrowser-" + Environment.UserName + (own != null ? "-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(own)))[..8] : "");
        }
    }

    /// <summary>Журнал для отладки — пишется только если задана переменная LITEBROWSER_DEBUG.</summary>
    public static void Log(string s)
    {
        if (Environment.GetEnvironmentVariable("LITEBROWSER_DEBUG") is not { Length: > 0 }) return;
        try { File.AppendAllText(Path.Combine(DataDir, "debug.log"), $"{DateTime.Now:HH:mm:ss.fff} {s}\r\n"); } catch { }
    }

    public static AppSettings Settings { get; private set; } = new();
    /// <summary>С какими настройками прокси реально запущен движок.</summary>
    public static string RunningSignature { get; private set; } = "off";
    public static bool RestartNeeded => Settings.EngineSignature() != RunningSignature;
    public static event Action? SettingsChanged;

    static Task<CoreWebView2Environment>? envTask;

    public static void Init()
    {
        Settings = AppSettings.Load(DataDir);
        StartupTrace.Mark("  настройки");
        Store.Load(DataDir);
        StartupTrace.Mark("  закладки и история");
        Blocklist.LoadCached(DataDir);
        StartupTrace.Mark("  список блокировки");
        Downloads.Load();
        StartupTrace.Mark("  загрузки");
    }

    public static void UpdateSettings(AppSettings s)
    {
        Settings = s.Normalize();
        Settings.Save(DataDir);
        SettingsChanged?.Invoke();
    }

    public static Task<CoreWebView2Environment> GetEnvironment() => envTask ??= CreateEnvironment();

    static async Task<CoreWebView2Environment> CreateEnvironment()
    {
        var s = Settings;
        var options = new CoreWebView2EnvironmentOptions
        {
            EnableTrackingPrevention = true,
            AreBrowserExtensionsEnabled = true,
            AdditionalBrowserArguments = BrowserArguments(s),
        };
        // После перезапуска старый процесс движка может ещё закрываться — пробуем несколько раз.
        StartupTrace.Mark("создаю движок WebView2");
        string? runtimeFolder = BundledRuntimeFolder();
        if (runtimeFolder != null)
        {
            try
            {
                // Prefer Evergreen when present so its automatic security updates remain active.
                CoreWebView2Environment.GetAvailableBrowserVersionString();
                runtimeFolder = null;
            }
            catch (WebView2RuntimeNotFoundException)
            {
                GrantFixedRuntimeSandboxAccess(runtimeFolder!);
                StartupTrace.Mark("использую WebView2 Runtime из сборки");
            }
        }
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(runtimeFolder, DataDir, options);
                StartupTrace.Mark("движок создан");
                RunningSignature = s.EngineSignature();
                return env;
            }
            catch (Exception) when (attempt < 20)
            {
                await Task.Delay(500);
            }
        }
    }

    public static bool HasBundledRuntime => BundledRuntimeFolder() != null;

    /// <summary>Работает на встроенном движке: он есть в папке браузера, а системного WebView2 нет.</summary>
    public static bool UsesBundledRuntime
    {
        get
        {
            if (!HasBundledRuntime) return false;
            try { CoreWebView2Environment.GetAvailableBrowserVersionString(); return false; }
            catch (WebView2RuntimeNotFoundException) { return true; }
            catch { return true; }
        }
    }

    static string? BundledRuntimeFolder()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "WebView2Runtime");
        return File.Exists(Path.Combine(path, "msedgewebview2.exe")) ? path : null;
    }

    /// <summary>Allow AppContainer renderer processes to read the bundled Fixed Version Runtime.</summary>
    static void GrantFixedRuntimeSandboxAccess(string path)
    {
        const string markerName = ".litebrowser-sandbox-acl-v1";
        string marker = Path.Combine(path, markerName);
        if (File.Exists(marker)) return;
        if (path.StartsWith("\\\\", StringComparison.Ordinal))
            throw new InvalidOperationException("Встроенный WebView2 Runtime нельзя запускать из сетевой папки. Скопируйте LiteBrowser на этот компьютер.");

        string icacls = Path.Combine(Environment.SystemDirectory, "icacls.exe");
        foreach (string sid in new[] { "S-1-15-2-2", "S-1-15-2-1" })
        {
            var start = new ProcessStartInfo(icacls)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add(path);
            start.ArgumentList.Add("/grant");
            start.ArgumentList.Add($"*{sid}:(OI)(CI)(RX)");
            start.ArgumentList.Add("/T");
            start.ArgumentList.Add("/C");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось настроить доступ к встроенному WebView2 Runtime.");
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Не удалось настроить доступ к встроенному WebView2 Runtime: нет прав на запись в папку " + path +
                    ". Распакуйте LiteBrowser в свою папку (например, в «Документы» или на рабочий стол), а не в Program Files.");
        }
        try { File.WriteAllText(marker, "1"); } catch { } // не записали метку — права настроятся ещё раз при следующем запуске
    }

    static string BrowserArguments(AppSettings s)
    {
        // Встроенный Tor: всё через его SOCKS5 (адреса сайтов тоже разрешает Tor), WebRTC — только через прокси
        if (s.TorEnabled) return $"--proxy-server=socks5://127.0.0.1:{TorService.SocksPort} --force-webrtc-ip-handling-policy=disable_non_proxied_udp";
        if (s.ProxyMode == "off") return "";
        var sb = new StringBuilder();
        string hostPort = $"{s.ProxyHost}:{s.ProxyPort}";
        if (s.ProxyMode == "all")
        {
            sb.Append($"--proxy-server={(s.ProxyType == "http" ? "http" : "socks5")}://{hostPort}");
        }
        else
        {
            // Только выбранные сайты — через PAC-скрипт, остальные напрямую
            string target = (s.ProxyType == "http" ? "PROXY " : "SOCKS5 ") + hostPort;
            string list = string.Join(",", s.ProxySites.Select(d => "\"" + d + "\""));
            string pac =
                "function FindProxyForURL(url, host) {" +
                $" var d = [{list}]; host = host.toLowerCase();" +
                " for (var i = 0; i < d.length; i++) { if (host === d[i] || dnsDomainIs(host, '.' + d[i])) return '" + target + "'; }" +
                " return 'DIRECT'; }";
            sb.Append("--proxy-pac-url=data:application/x-ns-proxy-autoconfig;base64,")
              .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(pac)));
        }
        // Не даём WebRTC раскрыть настоящий IP в обход прокси
        sb.Append(" --force-webrtc-ip-handling-policy=disable_non_proxied_udp");
        return sb.ToString();
    }

    public static async Task<(bool ok, int ms)> TestProxy(string host, int port)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(2000);
            await tcp.ConnectAsync(host, port, cts.Token);
            return (true, (int)sw.ElapsedMilliseconds);
        }
        catch { return (false, 0); }
    }
}
