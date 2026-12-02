using System.Diagnostics;
using System.Text;
using CefSharp;
using CefSharp.Handler;
using CefSharp.WinForms;

namespace CefProto;

// Пробный браузер на CefSharp: проверяем то, на чём держится LiteBrowser.
static class Program
{
    static readonly List<string> Log = new();
    static void Ok(bool c, string what) { lock (Log) Log.Add((c ? "OK   " : "FAIL ") + what); }
    static void Info(string s) { lock (Log) Log.Add("INFO " + s); }

    [STAThread]
    static void Main(string[] args)
    {
        string outFile = args.Length > 0 ? args[0] : "cefproto.txt";
        string root = Path.Combine(Path.GetTempPath(), "CefProto-" + Guid.NewGuid().ToString("N"));
        var sw = Stopwatch.StartNew();
        var settings = new CefSettings
        {
            RootCachePath = root,
            CachePath = Path.Combine(root, "default"),
            LogSeverity = LogSeverity.Disable,
        };
        // Свои страницы: https://lite.home/ отдаём из памяти (в LiteBrowser — из встроенного wwwroot)
        if (Environment.GetEnvironmentVariable("CEF_CHROME") == "1") { CefSharpSettings.RuntimeStyle = CefRuntimeStyle.Chrome; settings.CefCommandLineArgs.Add("load-extension", Environment.GetEnvironmentVariable("CEF_EXT")); settings.CefCommandLineArgs.Add("enable-unsafe-extension-debugging"); }
        settings.RegisterScheme(new CefCustomScheme { SchemeName = "https", DomainName = "lite.home", SchemeHandlerFactory = new LiteHomeFactory() });
        Ok(Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: null), "Cef.Initialize, Chromium " + Cef.ChromiumVersion);
        Info($"инициализация: {sw.ElapsedMilliseconds} мс");

        ApplicationConfiguration.Initialize();
        var form = new Form { Width = 1100, Height = 750, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, 0), ShowInTaskbar = false };
        var browser = new ChromiumWebBrowser("about:blank") { Dock = DockStyle.Fill };
        browser.RequestHandler = new BlockingRequestHandler();
        browser.DownloadHandler = new DownloadProbe();
        form.Controls.Add(browser);

        var gotMessage = new TaskCompletionSource<string>();
        browser.JavascriptMessageReceived += (_, e) => gotMessage.TrySetResult(e.Message?.ToString() ?? "");

        form.Shown += async (_, _) =>
        {
            try
            {
                await WaitInit(browser);
                Info($"браузер готов: {sw.ElapsedMilliseconds} мс");
                // 1. Скрипт до загрузки любой страницы (аналог AddScriptToExecuteOnDocumentCreatedAsync)
                await browser.GetDevToolsClient().Page.EnableAsync();
                var add = await browser.GetDevToolsClient().Page.AddScriptToEvaluateOnNewDocumentAsync("window.__lite = 'injected';");
                Ok(!string.IsNullOrEmpty(add.Identifier), "скрипт при создании документа (DevTools Page.addScriptToEvaluateOnNewDocument)");

                // 2. Своя страница lite.home + сообщение из JS в C# + ответ из C# в JS
                await Load(browser, "https://lite.home/test.html");
                var title = await Eval(browser, "document.title");
                Ok(title == "Lite home", "своя страница https://lite.home/ — заголовок: " + title);
                Ok(await Eval(browser, "window.__lite") == "injected", "внедрённый скрипт виден на странице");
                await browser.GetMainFrame().EvaluateScriptAsync("CefSharp.PostMessage(JSON.stringify({type:'hello', n: 42}))");
                var msg = await Task.WhenAny(gotMessage.Task, Task.Delay(5000)) == gotMessage.Task ? gotMessage.Task.Result : "(нет)";
                Ok(msg.Contains("hello"), "сообщение страница → браузер: " + msg);
                await browser.GetMainFrame().EvaluateScriptAsync("window.onLite && window.onLite({ok:true})");
                Ok(await Eval(browser, "String(window.__reply)") == "true", "ответ браузер → страница");

                // 3. Блокировка запросов (аналог WebResourceRequested): картинка с «/ads/» не загрузится
                var blocked = await Eval(browser, "new Promise(r => { const i = new Image(); i.onload = () => r('loaded'); i.onerror = () => r('blocked'); i.src = 'https://lite.home/ads/banner.png'; })");
                Ok(blocked == "blocked", "блокировка рекламы по адресу: " + blocked);

                // 4. Настоящий сайт
                await Load(browser, "https://example.com/");
                var t2 = await Eval(browser, "document.title");
                Ok(t2.Contains("Example"), "внешний сайт example.com — " + t2);
                Info("расширение на example.com: data-ext=" + await Eval(browser, "String(document.documentElement.getAttribute('data-ext'))") + ", стиль: " + (Environment.GetEnvironmentVariable("CEF_CHROME") == "1" ? "Chrome" : "Alloy"));
                Ok(await Eval(browser, "String(window.__lite)") == "injected", "внедрённый скрипт на внешнем сайте: " + await Eval(browser, "String(window.__lite)"));

                foreach (var (n, mime) in new[] { ("H.264 (mp4)", "video/mp4; codecs=\"avc1.42E01E\""), ("AAC", "audio/mp4; codecs=\"mp4a.40.2\""), ("VP9", "video/webm; codecs=\"vp9\""), ("AV1", "video/mp4; codecs=\"av01.0.05M.08\""), ("Opus", "audio/webm; codecs=\"opus\""), ("HEVC", "video/mp4; codecs=\"hvc1.1.6.L93.B0\"") })
                    Info($"кодек {n}: " + await Eval(browser, $"MediaSource.isTypeSupported('{mime}') + ' / ' + document.createElement('video').canPlayType('{mime}')"));
                Info("Widevine (DRM): " + await Eval(browser, "navigator.requestMediaKeySystemAccess('com.widevine.alpha', [{videoCapabilities:[{contentType:'video/mp4; codecs=\"avc1.42E01E\"'}]}]).then(() => 'есть', e => 'нет: ' + e.name)"));
                // 5. Контейнер: отдельный RequestContext со своими cookies
                await browser.GetMainFrame().EvaluateScriptAsync("document.cookie = 'who=main; path=/'");
                var ctx = new RequestContext(new RequestContextSettings { CachePath = Path.Combine(root, "container1") });
                var b2 = new ChromiumWebBrowser("https://example.com/", ctx) { Dock = DockStyle.Fill };
                var f2 = new Form { Width = 800, Height = 600, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, 800), ShowInTaskbar = false };
                f2.Controls.Add(b2); f2.Show();
                await WaitInit(b2); await Load(b2, "https://example.com/");
                var c1 = await Eval(browser, "document.cookie"); var c2 = await Eval(b2, "document.cookie");
                Ok(c1.Contains("who=main") && !c2.Contains("who=main"), $"контейнер: cookies раздельно (основной: '{c1}', контейнер: '{c2}')");

                // 6. Снимок страницы (для превью вкладок) через DevTools
                var shot = await browser.CaptureScreenshotAsync();
                Ok(shot.Length > 1000, $"снимок страницы — {shot.Length / 1024} КБ PNG");

                // 7. Расширения: что даёт CEF в этой версии
                Info("расширения Chrome: в CEF 156 — только через chrome-runtime, проверим отдельно");
            }
            catch (Exception ex) { Ok(false, ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                Info($"всё заняло {sw.ElapsedMilliseconds} мс");
                File.WriteAllLines(outFile, Log, Encoding.UTF8);
                form.Close();
            }
        };
        Application.Run(form);
        Cef.Shutdown();
        try { Directory.Delete(root, true); } catch { }
    }

    static Task WaitInit(ChromiumWebBrowser b)
    {
        if (b.IsBrowserInitialized) return Task.CompletedTask;
        var t = new TaskCompletionSource();
        b.IsBrowserInitializedChanged += (_, _) => t.TrySetResult();
        return t.Task;
    }

    static async Task Load(ChromiumWebBrowser b, string url)
    {
        var r = await b.LoadUrlAsync(url);
        if (!r.Success) throw new Exception($"не загрузилось {url}: {r.ErrorCode} {r.HttpStatusCode}");
    }

    static async Task<string> Eval(ChromiumWebBrowser b, string js)
    {
        var r = await b.GetMainFrame().EvaluateScriptAsync(js);
        return r.Success ? r.Result?.ToString() ?? "" : "ERR " + r.Message;
    }

    sealed class LiteHomeFactory : ISchemeHandlerFactory
    {
        public IResourceHandler? Create(IBrowser browser, IFrame frame, string schemeName, IRequest request)
        {
            var path = new Uri(request.Url).AbsolutePath;
            if (path == "/test.html")
                return ResourceHandler.FromString("<!doctype html><title>Lite home</title><script>window.onLite = d => window.__reply = d.ok;</script><h1>lite.home</h1>", ".html");
            if (path.StartsWith("/ads/")) return ResourceHandler.FromByteArray(new byte[] { 137, 80, 78, 71 }, "image/png");
            return ResourceHandler.ForErrorMessage("not found", System.Net.HttpStatusCode.NotFound);
        }
    }

    sealed class BlockingRequestHandler : RequestHandler
    {
        protected override IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
            => request.Url.Contains("/ads/") ? new Blocker() : null;
    }

    sealed class Blocker : ResourceRequestHandler
    {
        protected override CefReturnValue OnBeforeResourceLoad(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, IRequestCallback callback) => CefReturnValue.Cancel;
    }

    sealed class DownloadProbe : IDownloadHandler
    {
        public bool CanDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, string url, string requestMethod) => true;
        public bool OnBeforeDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IBeforeDownloadCallback callback) => false;
        public void OnDownloadUpdated(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IDownloadItemCallback callback) { }
    }
}
