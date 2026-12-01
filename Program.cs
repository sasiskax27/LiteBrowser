using System.Text;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LiteBrowser;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        StartupTrace.Mark("Main");
        // Диагностика переноса: только читает данные других браузеров и пишет сводку в файл
        if (args.Length == 2 && args[0] == "--import-check")
        {
            var lines = new List<string>();
            foreach (var p in Importer.Scan())
            {
                try { lines.Add($"{p.Browser} / {p.Profile}: закладок {Importer.ReadBookmarks(p).Count}, истории {Importer.ReadHistory(p).Count}"); }
                catch (Exception ex) { lines.Add($"{p.Browser} / {p.Profile}: ошибка — {ex.Message}"); }
            }
            File.WriteAllLines(args[1], lines.Count > 0 ? lines : new List<string> { "браузеры не найдены" });
            return;
        }

        // Самотест хранилища паролей во временной папке
        if (args.Length == 2 && args[0] == "--vault-selftest")
        {
            var log = new List<string>();
            void Check(string name, bool ok) => log.Add((ok ? "OK   " : "FAIL ") + name);
            var dir = Path.Combine(Path.GetTempPath(), "LiteVaultTest-" + Guid.NewGuid().ToString("N"));
            Vault.DirOverride = dir;
            try
            {
                Vault.Create("correct horse 1");
                Vault.Upsert(null, "https://example.com", "user@mail.ru", "S3cret-Пароль!");
                var raw = File.ReadAllText(Path.Combine(dir, "vault.json"));
                Check("в файле нет пароля открытым текстом", !raw.Contains("S3cret") && !raw.Contains("user@mail.ru") && !raw.Contains("example.com"));
                Vault.Lock();
                Check("после блокировки записи недоступны", !Vault.Unlocked && Vault.Count == 0);
                Check("неверный мастер-пароль не открывает", !Vault.Unlock("wrong password").ok);
                Check("верный мастер-пароль открывает", Vault.Unlock("correct horse 1").ok);
                var e = Vault.ForOrigin("https://www.example.com/login").FirstOrDefault();
                Check("пароль расшифрован верно и найден по сайту", e?.Password == "S3cret-Пароль!" && e.Username == "user@mail.ru");
                var bytes = File.ReadAllBytes(Path.Combine(dir, "vault.json"));
                var json = System.Text.Encoding.UTF8.GetString(bytes);
                var f = System.Text.Json.JsonSerializer.Deserialize<VaultFile>(json, AppSettings.Json)!;
                var data = Convert.FromBase64String(f.Data); data[0] ^= 1; f.Data = Convert.ToBase64String(data);
                File.WriteAllText(Path.Combine(dir, "vault.json"), System.Text.Json.JsonSerializer.Serialize(f, AppSettings.Json));
                Vault.Lock();
                Check("подменённый файл не открывается", !Vault.Unlock("correct horse 1").ok);
                File.WriteAllBytes(Path.Combine(dir, "vault.json"), bytes);
                Vault.ChangeMaster("correct horse 1", "new master 22");
                Vault.Lock();
                Check("после смены старый пароль не подходит", !Vault.Unlock("correct horse 1").ok);
                Check("после смены новый пароль подходит", Vault.Unlock("new master 22").ok && Vault.Count == 1);
                var csv = PasswordTools.ParseCsv("name,url,username,password,note\r\nvk,https://vk.com/login,ivan,\"pa,ss\"\"1\",\r\n");
                Check("CSV Chrome разобран", csv.Count == 1 && csv[0].origin == "https://vk.com" && csv[0].password == "pa,ss\"1");
                var ff = PasswordTools.ParseCsv("\"url\",\"username\",\"password\",\"httpRealm\"\n\"https://github.com\",\"me\",\"x1\",\"\"\n");
                Check("CSV Firefox разобран", ff.Count == 1 && ff[0].origin == "https://github.com");
                var bwExport = PasswordTools.ExportCsv(Vault.All());
                var back = PasswordTools.ParseCsv(bwExport);
                Check("экспорт в формат Bitwarden читается обратно", back.Count == 1 && back[0].password == "S3cret-Пароль!" && bwExport.StartsWith("folder,favorite,type,name"));
                var bw = PasswordTools.ParseCsv("folder,favorite,type,name,notes,fields,reprompt,login_uri,login_username,login_password,login_totp\nSocial,,login,VK,,,0,https://vk.com,ivan,pw123,\n");
                Check("CSV из Bitwarden разобран", bw.Count == 1 && bw[0].origin == "https://vk.com" && bw[0].username == "ivan" && bw[0].password == "pw123");
                Check("TOTP по тестовому вектору RFC 6238", Totp.CodeAt("otpauth://totp/x?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=8", 59, out _) == "94287082"
                                                       && Totp.CodeAt("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", 1111111109, out _) == "081804");
                var sf = Path.Combine(dir, "sync.lbsync");
                Sync.WriteRemote(sf, "sync-pass-123", new SyncBundle { Bookmarks = { new Bookmark { Title = "VK", Url = "https://vk.com/" } }, Vault = "{}" });
                var sraw = File.ReadAllText(sf);
                var sb = Sync.ReadRemote(sf, "sync-pass-123");
                Check("синхронизация: файл зашифрован и читается обратно", !sraw.Contains("vk.com") && sb?.Bookmarks.Count == 1 && sb.Bookmarks[0].Url == "https://vk.com/");
                bool syncWrong = false; try { Sync.ReadRemote(sf, "wrong-password"); } catch (UnauthorizedAccessException) { syncWrong = true; }
                Check("синхронизация: неверный пароль не подходит", syncWrong);
                var g = PasswordTools.Generate(20);
                Check("генератор: 20 символов, все группы", g.Length == 20 && g.Any(char.IsUpper) && g.Any(char.IsLower) && g.Any(char.IsDigit) && g.Any(c => !char.IsLetterOrDigit(c)));
                // Перенос из Chromium: v10 (AES-GCM), старый DPAPI, v20 (привязан к Chrome — пропускаем)
                var ck = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
                var plain = System.Text.Encoding.UTF8.GetBytes("пароль-123");
                var ct = new byte[plain.Length]; var tag = new byte[16];
                using (var gcm = new System.Security.Cryptography.AesGcm(ck, 16)) gcm.Encrypt(nonce, plain, ct, tag);
                var v10 = "v10"u8.ToArray().Concat(nonce).Concat(ct).Concat(tag).ToArray();
                var dp = System.Security.Cryptography.ProtectedData.Protect(plain, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                Check("перенос паролей: v10, DPAPI, v20", PasswordImport.Decrypt(v10, ck, out _) == "пароль-123" && PasswordImport.Decrypt(dp, null, out _) == "пароль-123"
                    && PasswordImport.Decrypt("v20xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"u8.ToArray(), ck, out bool bound) == null && bound);
            }
            catch (Exception ex) { log.Add("FAIL исключение: " + ex); }
            finally { Vault.Lock(); try { Directory.Delete(dir, true); } catch { } }
            File.WriteAllLines(args[1], log);
            return;
        }

        // Самотест блокировщика рекламы на настоящих списках
        if (args.Length == 2 && args[0] == "--adblock-selftest")
        {
            var log = new List<string>();
            void Check(string name, bool ok) => log.Add((ok ? "OK   " : "FAIL ") + name);
            try
            {
                var s = new AppSettings();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                AdBlock.UpdateAsync(s, force: true).GetAwaiter().GetResult();
                log.Add($"загрузка и разбор: {sw.ElapsedMilliseconds} мс");
                foreach (var l in AdBlock.Lists)
                    log.Add($"     {l.Name}: правил {AdBlock.Status[l.Id].Rules}, ошибка: {AdBlock.Status[l.Id].Error ?? "нет"}");
                var e = AdBlock.Engine;
                log.Add($"     сетевых правил {e.NetworkRules}, скрытия {e.CosmeticRules}, общий CSS {e.GenericCss.Length / 1024} КБ");
                Check("doubleclick.net блокируется", AdBlock.ShouldBlock("securepubads.g.doubleclick.net", "example.com"));
                Check("google-analytics блокируется (EasyPrivacy)", AdBlock.ShouldBlock("www.google-analytics.com", "example.com"));
                Check("Яндекс.Метрика блокируется", AdBlock.ShouldBlock("mc.yandex.ru", "lenta.ru"));
                Check("vk.com на vk.com не блокируется", !AdBlock.ShouldBlock("vk.com", "vk.com"));
                Check("youtube.com не блокируется", !AdBlock.ShouldBlock("www.youtube.com", "www.youtube.com"));
                Check("github.com не блокируется", !AdBlock.ShouldBlock("github.githubassets.com", "github.com"));
                Check("yandex.ru не блокируется", !AdBlock.ShouldBlock("yandex.ru", "yandex.ru"));
                Check("есть правила скрытия для youtube.com", AdBlock.PageScript("www.youtube.com").Contains("lite-ab-s"));
                log.Add($"     правил по адресам: {AdBlock.PatternRules}");
                bool B(string url, string page, ResType t = ResType.Script) => AdBlock.ShouldBlock(url, new Uri(url).Host, page, t);
                Check("yandex.ru/ads/system/context.js блокируется", B("https://yandex.ru/ads/system/context.js", "lenta.ru"));
                Check("an.yandex.ru/system/context.js блокируется", B("https://an.yandex.ru/system/context.js", "lenta.ru"));
                Check("ads.adfox.ru блокируется", B("https://ads.adfox.ru/12345/getCode?p1=a", "lenta.ru"));
                Check("googletagservices gpt.js блокируется", B("https://securepubads.g.doubleclick.net/tag/js/gpt.js", "rbc.ru"));
                Check("баннер по пути /banners/ блокируется", B("https://cdn.example-news.ru/banners/top_728x90.gif", "example-news.ru", ResType.Image) ||
                                                            B("https://example.com/ads/banner.gif", "example.com", ResType.Image));
                Check("картинки lenta.ru не блокируются", !B("https://icdn.lenta.ru/images/2026/11/21/photo.jpg", "lenta.ru", ResType.Image));
                Check("скрипт lenta.ru не блокируется", !B("https://lenta.ru/static/js/app.min.js", "lenta.ru"));
                Check("yastatic.net (jQuery Яндекса) не блокируется", !B("https://yastatic.net/jquery/3.3.1/jquery.min.js", "lenta.ru"));
                Check("видео youtube не блокируется", !B("https://rr1---sn-abc.googlevideo.com/videoplayback?id=1", "www.youtube.com", ResType.Media));
                Check("vk.com api не блокируется", !B("https://api.vk.com/method/users.get", "vk.com", ResType.Xhr));
                Check("mail.ru почта не блокируется", !B("https://e.mail.ru/inbox/", "e.mail.ru", ResType.Xhr));
                sw.Restart();
                var urls = new[] { "https://lenta.ru/static/js/app.min.js", "https://icdn.lenta.ru/images/2026/a/b/c.jpg", "https://yandex.ru/ads/system/context.js",
                                   "https://www.youtube.com/s/player/abc/base.js", "https://api.vk.com/method/wall.get?owner_id=1&v=5.131" };
                for (int i = 0; i < 20_000; i++) { var u = urls[i % urls.Length]; AdBlock.ShouldBlock(u + "?r=" + i, new Uri(u).Host, "lenta.ru", ResType.Script); }
                log.Add($"скорость по адресам (с первой компиляцией правил): 20 000 проверок за {sw.ElapsedMilliseconds} мс");
                sw.Restart();
                for (int i = 0; i < 20_000; i++) { var u = urls[i % urls.Length]; AdBlock.ShouldBlock(u + "?r=" + i, new Uri(u).Host, "lenta.ru", ResType.Script); }
                log.Add($"скорость по адресам (повторно): 20 000 проверок за {sw.ElapsedMilliseconds} мс");
                sw.Restart();
                for (int i = 0; i < 100_000; i++) AdBlock.ShouldBlock("cdn" + (i % 50) + ".static.example-site.com", "example-site.com");
                log.Add($"скорость: 100 000 проверок за {sw.ElapsedMilliseconds} мс");
            }
            catch (Exception ex) { log.Add("FAIL исключение: " + ex); }
            File.WriteAllLines(args[1], log);
            return;
        }

        // Самотест встроенного ИИ: --ai-selftest <файл> <gpu|cpu>
        if (args.Length == 3 && args[0] == "--ai-selftest")
        {
            var log = new List<string>();
            try
            {
                AppEnv.Init();
                bool gpu = args[2] == "gpu";
                var m = LocalAi.Models[0];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                LocalAi.DownloadAsync(m, gpu).GetAwaiter().GetResult();
                log.Add($"загрузка: {sw.Elapsed.TotalSeconds:0} с, {LocalAi.Status}, модель скачана: {LocalAi.IsDownloaded(m)}");
                sw.Restart();
                LocalAi.EnsureLoadedAsync(m, gpu, CancellationToken.None).GetAwaiter().GetResult();
                log.Add($"модель загружена за {sw.Elapsed.TotalSeconds:0.0} с, движок: {LocalAi.LoadedBackend}");
                var answer = new StringBuilder();
                int tokens = 0;
                sw.Restart();
                LocalAi.GenerateAsync(new[]
                {
                    new AiMessage("system", AiService.SystemPrompt),
                    new AiMessage("user", "Привет! Ответь двумя предложениями: что такое веб-браузер?"),
                }, t => { answer.Append(t); tokens++; }, CancellationToken.None).GetAwaiter().GetResult();
                log.Add($"ответ ({tokens} токенов за {sw.Elapsed.TotalSeconds:0.0} с, {tokens / Math.Max(0.1, sw.Elapsed.TotalSeconds):0.0} ток/с):");
                log.Add(answer.ToString().Trim());
                int t2 = 0; sw.Restart();
                LocalAi.GenerateAsync(new[] { new AiMessage("user", "Назови три столицы Европы списком.") }, _ => t2++, CancellationToken.None).GetAwaiter().GetResult();
                log.Add($"второй ответ: {t2} токенов, {t2 / Math.Max(0.1, sw.Elapsed.TotalSeconds):0.0} ток/с");
            }
            catch (Exception ex) { log.Add("FAIL " + ex); }
            File.WriteAllLines(args[1], log);
            return;
        }

        if (args.Length == 4 && args[0] == "--download-test")
        {
            ApplicationConfiguration.Initialize();
            DownloadSelfTest.Run(args[1], args[2], args[3] == "handled");
            return;
        }

        if (args.Length == 3 && args[0] == "--ytsubs-selftest")
        {
            ApplicationConfiguration.Initialize();
            YtSubsSelfTest.Run(args[1], args[2]);
            return;
        }
        if (args.Length == 2 && args[0] == "--wv2setup-selftest")
        {
            WebView2Setup.SelfTest(args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--dl-selftest")
        {
            DirectDownloadSelfTest.Run(args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--record-selftest")
        {
            ApplicationConfiguration.Initialize();
            RecordSelfTest.Run(args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--video-selftest")
        {
            ApplicationConfiguration.Initialize();
            VideoSelfTest.Run(args[1], args[2]);
            return;
        }

        if (args.Length >= 2 && args[0] == "--tor-selftest")
        {
            TorSelfTest.Run(args[1], args.Length > 2 ? args[2] : null);
            return;
        }

        if (args.Length == 2 && args[0] == "--devtools-selftest")
        {
            ApplicationConfiguration.Initialize();
            DevToolsSelfTest.Run(args[1]);
            return;
        }

        if (args.Length == 2 && args[0] == "--ext-selftest")
        {
            ApplicationConfiguration.Initialize();
            ExtensionSelfTest.Run(args[1]);
            return;
        }

        // Редактор скриншота для любой картинки: LiteBrowser.exe --edit-image "файл.png"
        if (args.Length == 2 && args[0] == "--edit-image" && File.Exists(args[1]))
        {
            ApplicationConfiguration.Initialize();
            AppEnv.Init();
            Theme.ApplyPalette(AppEnv.Settings.UiTheme, AppEnv.Settings.Accent);
            Application.Run(new ScreenshotEditor(args[1]));
            return;
        }

        if (args.Contains("--uninstall")) { Installer.Uninstall(args.Contains("--quiet")); return; }
        if (args.Contains("--install")) { Installer.Install(args.Contains("--quiet")); return; }

        bool restore = args.Contains("--restore");
        bool guest = args.Contains("--guest");
        bool incognito = args.Contains("--incognito") || guest;
        string? url = args.FirstOrDefault(a => !a.StartsWith("--"));

        // Если браузер уже открыт — передаём ему ссылку и выходим
        using var mutex = new Mutex(true, AppEnv.InstanceName, out bool first);
        if (!first && !restore && SingleInstance.Send((guest ? "guest" : incognito ? "incognito" : "normal") + "\n" + (url ?? "")))
            return;

        // Убираем старую версию, оставшуюся после обновления
        try { File.Delete(Path.ChangeExtension(Environment.ProcessPath!, ".old")); } catch { }

        ApplicationConfiguration.Initialize();
        StartupTrace.Mark("до AppEnv.Init");
        AppEnv.Init();
        StartupTrace.Mark("AppEnv.Init");
        CrashReport.Install();
        if (SystemIntegration.IsInstalled) Installer.RegisterUninstall();
        Theme.ApplyPalette(AppEnv.Settings.UiTheme, AppEnv.Settings.Accent);
        Application.Run(new BrowserApp(url, incognito, restore, guest));
    }
}

static class SingleInstance
{
    static string PipeName => AppEnv.InstanceName;

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    public static bool Send(string message)
    {
        try
        {
            AllowSetForegroundWindow(-1);
            using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            c.Connect(1500);
            using var w = new StreamWriter(c);
            w.Write(message);
            w.Flush();
            return true;
        }
        catch { return false; }
    }

    public static void Listen(Action<string> onMessage)
    {
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var s = new NamedPipeServerStream(PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    s.WaitForConnection();
                    using var r = new StreamReader(s);
                    var msg = r.ReadToEnd();
                    if (msg.Length < 10000) onMessage(msg);
                }
                catch { Thread.Sleep(500); }
            }
        }) { IsBackground = true, Name = "LiteBrowser pipe" }.Start();
    }
}

/// <summary>Управляет окнами: приложение живёт, пока открыто хоть одно окно.</summary>
sealed class BrowserApp : ApplicationContext
{
    public static BrowserApp Instance { get; private set; } = null!;
    readonly List<MainForm> windows = new();
    readonly System.Windows.Forms.Timer flush = new() { Interval = 3000 };
    readonly Control invoker = new();
    MainForm? lastActive;

    public BrowserApp(string? url, bool incognito, bool restore, bool guest = false)
    {
        Instance = this;
        _ = invoker.Handle;
        // Пароль на браузер — до открытия окон
        if (AppLock.Enabled && !guest && !AppLock.Prompt()) { Environment.Exit(0); return; }
        bool crashed = Store.MarkRunning();
        int ticks = 0;
        flush.Tick += (_, _) =>
        {
            Store.Flush();
            // Каждые 15 секунд запоминаем вкладки — на случай, если браузер закроется неожиданно
            if (++ticks % 5 == 0 && windows.Any(w => !w.Incognito))
                try { Store.SaveCrashWindows(OpenSessions()); } catch { }
            // Автоблокировка менеджера паролей
            int min = AppEnv.Settings.AutoLockMinutes;
            if (min > 0 && Vault.Unlocked && (DateTime.Now - Vault.LastUsed).TotalMinutes >= min) Vault.Lock();
        };
        flush.Start();
        // Блокируем пароли, когда пользователь блокирует Windows (Win+L)
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) { Vault.Lock(); if (AppLock.Enabled) invoker.BeginInvoke(LockWindows); }
            else if (e.Reason == SessionSwitchReason.SessionUnlock && locked) invoker.BeginInvoke(UnlockWindows);
        };
        SingleInstance.Listen(m => invoker.BeginInvoke(() => OnRemote(m)));

        List<string>? tabs = null;
        int active = 0;
        Session? session = null;
        var extra = new List<Session>();
        if (url == null && !incognito && (restore || AppEnv.Settings.RestoreSession))
        {
            // Восстанавливаем все окна, а не только первое
            var saved = Store.LoadWindows();
            if (saved.Count > 0) { var s = saved[0]; tabs = s.Tabs; active = s.Active; session = s; extra = saved.Skip(1).ToList(); }
        }
        var first = OpenWindow(incognito, url, tabs, active, session, guest);
        foreach (var s in extra) OpenWindow(false, null, s.Tabs, s.Active, s);
        if (crashed && tabs == null && !incognito && Store.LoadCrashWindows() is { Count: > 0 } cs) first.OfferCrashRestore(cs);
        // Прошлый раз браузер закрылся из-за ошибки — предлагаем отчёт (один раз)
        if (CrashReport.TakeUnseenFatal() is { } fatal)
            first.Shown += (_, _) => first.BeginInvoke(() => CrashReport.Ask(fatal, L.T("В прошлый раз LiteBrowser закрылся из-за ошибки.")));
        else _ = first.RunStartupChecks();
        _ = first.RunStartupSync();

        if (AppEnv.Settings.BlockAds && AppEnv.Settings.ExtendedBlocklist)
            _ = Blocklist.UpdateAsync(AppEnv.DataDir, AppEnv.Settings, force: false);
        _ = AdBlock.InitAsync(AppEnv.Settings);
        _ = Parental.InitAsync();
        if (AppEnv.Settings.TorEnabled) _ = TorService.StartAsync(AppEnv.Settings.TorBridges);
    }

    bool locked;

    /// <summary>Win+L — прячем окна браузера; после входа в Windows спрашиваем PIN.</summary>
    void LockWindows()
    {
        locked = true;
        foreach (var w in windows) w.Hide();
    }

    void UnlockWindows()
    {
        if (!AppLock.Prompt()) { foreach (var w in windows.ToList()) w.Close(); return; }
        locked = false;
        foreach (var w in windows) w.Show();
        windows.LastOrDefault()?.Activate();
    }

    void OnRemote(string msg)
    {
        if (locked) return;
        var parts = msg.Split('\n', 2);
        bool inc = parts[0] == "incognito";
        string? url = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
        if (parts[0] == "guest") { OpenGuest(); return; }
        if (inc) { OpenWindow(true, url); return; }
        // Повторный запуск без ссылки (ярлык, значок на панели задач) — новое окно, как в Chrome.
        // Ссылка из другой программы — вкладкой в последнее окно.
        if (url == null) { OpenWindow(false); return; }
        var target = lastActive is { IsDisposed: false, Incognito: false } ? lastActive : windows.FirstOrDefault(w => !w.Incognito);
        if (target != null) target.OpenFromOutside(url);
        else OpenWindow(false, url);
    }

    public bool IsMainWindow(MainForm f) => windows.FirstOrDefault(w => !w.Incognito) == f;

    /// <summary>Где-то начался или кончился звук — обновить кнопку «Сейчас играет» во всех окнах.</summary>
    public void NotifyAudio() { foreach (var w in windows.ToList()) w.UpdateMediaButton(); }

    /// <summary>Все вкладки всех окон — для диспетчера задач.</summary>
    public IEnumerable<(MainForm form, BrowserTab tab)> AllTabs() =>
        windows.Where(w => !w.IsDisposed).SelectMany(w => w.Tabs.Select(t => (w, t)));

    /// <summary>Вкладки всех обычных окон (окно, которое сейчас активно, — первым).</summary>
    public List<Session> OpenSessions() =>
        windows.Where(w => !w.Incognito && !w.IsDisposed).OrderByDescending(w => w == lastActive).Select(w => w.GetSession()).Where(s => s.Tabs.Count > 0).ToList();

    bool exitingAll;

    /// <summary>Окно закрывается: если это последнее обычное окно — запоминаем его вкладки (при «Выходе» — уже сохранены все окна).</summary>
    public void OnWindowClosing(MainForm f)
    {
        if (exitingAll || f.Incognito || !AppEnv.Settings.RestoreSession) return;
        if (windows.Count(w => !w.Incognito && !w.IsDisposed) <= 1) Store.SaveWindows(new() { f.GetSession() });
    }

    /// <summary>«Выход»: закрыть все окна, запомнив вкладки каждого — при следующем запуске окна вернутся.</summary>
    public void ExitAll()
    {
        Store.SaveWindows(OpenSessions());
        exitingAll = true;
        foreach (var w in windows.ToList()) w.Close();
    }

    /// <summary>Открыть адрес в окне, выделенном под сайт (или создать такое окно).</summary>
    public void OpenInRuleWindow(string rule, string url)
    {
        var w = windows.FirstOrDefault(x => !x.IsDisposed && x.DedicatedRule == rule);
        if (w != null) { w.OpenFromOutside(url); w.Activate(); return; }
        var f = OpenWindow(false, url);
        f.SetDedicated(rule);
    }

    /// <summary>Гостевое окно — для того, кто сел за ваш компьютер: ваших данных не видно, после закрытия ничего не остаётся.</summary>
    public void OpenGuest() => OpenWindow(true, guest: true);

    public MainForm OpenWindow(bool incognito, string? url = null, List<string>? tabs = null, int active = 0, Session? session = null, bool guest = false)
    {
        var f = new MainForm(incognito, url, tabs, active, guest) { StartSession = session };
        windows.Add(f);
        f.Activated += (_, _) => lastActive = f;
        f.FormClosed += (_, _) =>
        {
            windows.Remove(f);
            if (lastActive == f) lastActive = windows.LastOrDefault();
            if (windows.Count > 0) return;
            Store.Flush();
            Sync.PushOnExit();
            TorService.Stop();
            Store.MarkClosed();
            ExitThread();
        };
        f.Show();
        return f;
    }

    /// <summary>Перезапуск с сохранением вкладок (нужен после смены прокси).</summary>
    public void Restart()
    {
        Store.SaveWindows(OpenSessions());
        Store.Flush();
        Store.MarkClosed();
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restore") { UseShellExecute = false });
        foreach (var w in windows.ToList()) w.Close();
    }
}

/// <summary>Ярлыки и регистрация браузером по умолчанию (только для текущего пользователя).</summary>
static class SystemIntegration
{
    static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiteBrowser");
    static string Exe => Path.Combine(InstallDir, "LiteBrowser.exe");

    public static bool IsInstalled => Environment.ProcessPath!.Equals(Exe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Если браузер запущен, например, из «Загрузок» — копируем его в папку программ, чтобы ярлыки и ссылки не сломались.</summary>
    public static void EnsureInstalled()
    {
        if (IsInstalled) return;
        Directory.CreateDirectory(InstallDir);
        if (File.Exists(Exe))
        {
            var old = Path.ChangeExtension(Exe, ".old");
            try { if (File.Exists(old)) File.Delete(old); File.Move(Exe, old); } catch { }
        }
        File.Copy(Environment.ProcessPath!, Exe, true);
        Installer.RegisterUninstall();
    }

    public static bool IsDefaultBrowser()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            return (k?.GetValue("ProgId") as string) == "LiteBrowserURL";
        }
        catch { return false; }
    }

    public static void CreateShortcuts()
    {
        EnsureInstalled();
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell недоступен");
        dynamic shell = Activator.CreateInstance(shellType)!;
        foreach (var dir in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                     Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                 })
        {
            dynamic lnk = shell.CreateShortcut(Path.Combine(dir, "LiteBrowser.lnk"));
            lnk.TargetPath = Exe;
            lnk.WorkingDirectory = Path.GetDirectoryName(Exe);
            lnk.Description = "LiteBrowser — лёгкий и безопасный браузер";
            lnk.IconLocation = Exe + ",0";
            lnk.Save();
        }
    }

    public static void RegisterAsBrowser()
    {
        EnsureInstalled();
        if (!File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LiteBrowser.lnk")))
            try { CreateShortcuts(); } catch { }
        string exe = Exe, open = $"\"{exe}\" \"%1\"", icon = exe + ",0";
        const string app = @"Software\Clients\StartMenuInternet\LiteBrowser";
        using (var k = Registry.CurrentUser.CreateSubKey(app)) k.SetValue("", "LiteBrowser");
        using (var k = Registry.CurrentUser.CreateSubKey(app + @"\DefaultIcon")) k.SetValue("", icon);
        using (var k = Registry.CurrentUser.CreateSubKey(app + @"\shell\open\command")) k.SetValue("", $"\"{exe}\"");
        using (var k = Registry.CurrentUser.CreateSubKey(app + @"\Capabilities"))
        {
            k.SetValue("ApplicationName", "LiteBrowser");
            k.SetValue("ApplicationDescription", "Лёгкий и безопасный браузер");
            k.SetValue("ApplicationIcon", icon);
        }
        using (var k = Registry.CurrentUser.CreateSubKey(app + @"\Capabilities\URLAssociations"))
        {
            k.SetValue("http", "LiteBrowserURL");
            k.SetValue("https", "LiteBrowserURL");
        }
        using (var k = Registry.CurrentUser.CreateSubKey(app + @"\Capabilities\FileAssociations"))
        {
            k.SetValue(".htm", "LiteBrowserHTML");
            k.SetValue(".html", "LiteBrowserHTML");
        }
        using (var k = Registry.CurrentUser.CreateSubKey(app + @"\Capabilities\StartMenu")) k.SetValue("StartMenuInternet", "LiteBrowser");
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications")) k.SetValue("LiteBrowser", app + @"\Capabilities");

        foreach (var (progId, name) in new[] { ("LiteBrowserURL", "LiteBrowser URL"), ("LiteBrowserHTML", "LiteBrowser HTML") })
        {
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + progId))
            {
                k.SetValue("", name);
                if (progId == "LiteBrowserURL") k.SetValue("URL Protocol", "");
            }
            using (var k = Registry.CurrentUser.CreateSubKey(@$"Software\Classes\{progId}\DefaultIcon")) k.SetValue("", icon);
            using (var k = Registry.CurrentUser.CreateSubKey(@$"Software\Classes\{progId}\shell\open\command")) k.SetValue("", open);
        }

        // Windows не даёт программам самим назначать браузер — открываем окно выбора
        Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=LiteBrowser") { UseShellExecute = true });
    }
}
