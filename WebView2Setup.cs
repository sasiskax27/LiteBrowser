using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Web.WebView2.Core;

namespace LiteBrowser;

/// <summary>
/// Установка WebView2, если его нет в системе: качаем официальный установщик Microsoft (~2 МБ),
/// проверяем цифровую подпись Microsoft и запускаем. Он ставит движок для текущего пользователя
/// (или для всех, если у пользователя есть права), дальше Windows обновляет движок сама.
/// </summary>
static class WebView2Setup
{
    /// <summary>Официальная ссылка Microsoft на Evergreen Bootstrapper.</summary>
    const string BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    public static bool IsInstalled()
    {
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); return true; }
        catch { return false; }
    }

    public static async Task<string> DownloadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "LiteBrowser-WebView2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "MicrosoftEdgeWebview2Setup.exe");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LiteBrowser/" + AppEnv.Version);
        using var resp = await http.GetAsync(BootstrapperUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var final = resp.RequestMessage?.RequestUri;
        if (final == null || final.Scheme != "https" || !final.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Установщик отдал не сервер Microsoft (" + final?.Host + ")");
        long total = resp.Content.Headers.ContentLength ?? 0;
        if (total > 50_000_000) throw new InvalidDataException("Подозрительно большой установщик");
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(path))
        {
            var buf = new byte[81920];
            long got = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                got += n;
                if (got > 50_000_000) throw new InvalidDataException("Подозрительно большой установщик");
                if (total > 0) progress?.Report((double)got / total);
            }
        }
        VerifyMicrosoftSignature(path);
        return path;
    }

    /// <summary>Подпись должна быть действительной (WinVerifyTrust) и принадлежать Microsoft Corporation.</summary>
    public static void VerifyMicrosoftSignature(string path)
    {
        int rc = WinTrust.Verify(path);
        if (rc != 0) throw new InvalidDataException($"У установщика недействительная цифровая подпись (0x{rc:X8})");
#pragma warning disable SYSLIB0057
        using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        var org = cert.GetNameInfo(X509NameType.SimpleName, false);
        if (!cert.Subject.Contains("O=Microsoft Corporation", StringComparison.Ordinal))
            throw new InvalidDataException("Установщик подписан не Microsoft: " + org);
    }

    /// <summary>Запускает установщик и ждёт его. true — движок появился.</summary>
    public static async Task<bool> RunAsync(string installer)
    {
        try
        {
            // /silent /install — без окон установщика (прогресс показываем сами). Если для установки
            // нужны права администратора, Windows спросит сама.
            using var p = Process.Start(new ProcessStartInfo(installer, "/silent /install") { UseShellExecute = true })
                ?? throw new InvalidOperationException("Не удалось запустить установщик");
            await p.WaitForExitAsync();
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(installer)!, true); } catch { }
        }
        for (int i = 0; i < 10 && !IsInstalled(); i++) await Task.Delay(500);
        return IsInstalled();
    }

    /// <summary>Окно «Нет движка — установить?» с ходом установки. true — установлено, браузер можно перезапускать.</summary>
    public static bool Offer(IWin32Window? owner)
    {
        using var f = new SetupForm();
        return f.ShowDialog(owner) == DialogResult.OK;
    }

    sealed class SetupForm : Form
    {
        readonly Label text = new() { AutoSize = false };
        readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1000, Visible = false };
        readonly RoundButton install = new() { Text = "Установить", FlatStyle = FlatStyle.Flat };
        readonly RoundButton cancel = new() { Text = "Закрыть", FlatStyle = FlatStyle.Flat };
        CancellationTokenSource? cts;
        bool busy;

        public SetupForm()
        {
            Text = "LiteBrowser";
            Icon = Theme.MakeAppIcon();
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            BackColor = Theme.Toolbar; ForeColor = Theme.Text;
            Font = Theme.GetFont("Segoe UI", 10f);
            ClientSize = new Size(Theme.S(480), Theme.S(260));
            text.Text = "Для работы LiteBrowser нужен движок Microsoft Edge WebView2 (Chromium). В этой Windows его нет.\n\n" +
                        "LiteBrowser может скачать официальный установщик Microsoft (около 2 МБ) и поставить движок. " +
                        "Дальше Windows будет обновлять его сама.";
            install.BackColor = Theme.Accent; install.ForeColor = Color.FromArgb(13, 16, 32);
            install.Font = Theme.GetFont("Segoe UI", 10f, FontStyle.Bold);
            cancel.BackColor = Theme.Field; cancel.ForeColor = Theme.Text;
            install.FlatAppearance.BorderSize = cancel.FlatAppearance.BorderSize = 0;
            int pad = Theme.S(18), bh = Theme.S(36), bw = Theme.S(130);
            text.SetBounds(pad, pad, ClientSize.Width - pad * 2, Theme.S(150));
            bar.SetBounds(pad, Theme.S(176), ClientSize.Width - pad * 2, Theme.S(8));
            install.SetBounds(ClientSize.Width - pad - bw, ClientSize.Height - pad - bh, bw, bh);
            cancel.SetBounds(install.Left - Theme.S(10) - bw, install.Top, bw, bh);
            Controls.AddRange(new Control[] { text, bar, install, cancel });
            AcceptButton = install;
            install.Click += async (_, _) => await Run();
            cancel.Click += (_, _) => { if (busy) cts?.Cancel(); else { DialogResult = DialogResult.Cancel; Close(); } };
            FormClosing += (_, e) => { if (busy) { e.Cancel = true; cts?.Cancel(); } };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { Theme.StyleTitleBar(Handle, Theme.Toolbar); } catch { }
        }

        async Task Run()
        {
            busy = true; install.Enabled = false; cancel.Text = "Отмена";
            bar.Visible = true; bar.Style = ProgressBarStyle.Continuous; bar.Value = 0;
            cts = new CancellationTokenSource();
            try
            {
                text.Text = "Скачиваю установщик с сервера Microsoft…";
                var path = await DownloadAsync(new Progress<double>(v => bar.Value = (int)Math.Clamp(v * 1000, 0, 1000)), cts.Token);
                text.Text = "Подпись Microsoft проверена. Устанавливаю движок — это займёт минуту-две…";
                bar.Style = ProgressBarStyle.Marquee;
                cancel.Enabled = false;
                if (await RunAsync(path)) { busy = false; DialogResult = DialogResult.OK; Close(); return; }
                text.Text = "Установка не завершилась. Можно попробовать ещё раз или поставить движок вручную с сайта Microsoft:\n" +
                            "developer.microsoft.com/microsoft-edge/webview2";
            }
            catch (OperationCanceledException) { text.Text = "Установка отменена."; }
            catch (Exception ex) { text.Text = "Не получилось: " + ex.Message + "\n\nМожно попробовать ещё раз или поставить движок вручную: developer.microsoft.com/microsoft-edge/webview2"; }
            busy = false; bar.Visible = false; bar.Style = ProgressBarStyle.Continuous;
            install.Enabled = true; install.Text = "Ещё раз"; cancel.Enabled = true; cancel.Text = "Закрыть";
        }
    }

    static class WinTrust
    {
        static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FileInfo
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Data
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData, pSIPClientData;
            public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData, pwszURLReference;
            public uint dwProvFlags, dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid action, [In] ref Data data);

        public static int Verify(string path)
        {
            var fi = new FileInfo { cbStruct = (uint)Marshal.SizeOf<FileInfo>(), pcwszFilePath = path };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfo>());
            try
            {
                Marshal.StructureToPtr(fi, pFile, false);
                var d = new Data
                {
                    cbStruct = (uint)Marshal.SizeOf<Data>(),
                    dwUIChoice = 2,          // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                    dwUnionChoice = 1,       // WTD_CHOICE_FILE
                    pFile = pFile,
                    dwStateAction = 0,       // WTD_STATEACTION_IGNORE
                };
                var g = GenericVerifyV2;
                return WinVerifyTrust(IntPtr.Zero, ref g, ref d);
            }
            finally
            {
                Marshal.DestroyStructure<FileInfo>(pFile);
                Marshal.FreeHGlobal(pFile);
            }
        }
    }

    /// <summary>Самотест: скачать установщик, проверить подпись и что испорченный файл отклоняется. Сам установщик не запускается.</summary>
    public static void SelfTest(string outFile)
    {
        var log = new List<string>();
        void Ok(bool cond, string what) => log.Add((cond ? "OK   " : "FAIL ") + what);
        string? path = null;
        try
        {
            log.Add("WebView2 в системе: " + (IsInstalled() ? CoreWebView2Environment.GetAvailableBrowserVersionString() : "нет"));
            path = DownloadAsync(null, CancellationToken.None).GetAwaiter().GetResult();
            Ok(File.Exists(path) && new System.IO.FileInfo(path).Length > 100_000, $"установщик скачан и подпись Microsoft проверена — {new System.IO.FileInfo(path).Length / 1024} КБ");
            var bad = path + ".bad.exe";
            File.Copy(path, bad);
            using (var fs = new FileStream(bad, FileMode.Open)) { fs.Seek(fs.Length / 2, SeekOrigin.Begin); int b = fs.ReadByte(); fs.Seek(-1, SeekOrigin.Current); fs.WriteByte((byte)(b ^ 0xFF)); }
            string? err = null;
            try { VerifyMicrosoftSignature(bad); } catch (Exception ex) { err = ex.Message; }
            Ok(err != null, "испорченный установщик отклоняется — " + err);
            var notSigned = Path.Combine(Path.GetDirectoryName(path)!, "plain.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), notSigned);
            err = null;
            try { VerifyMicrosoftSignature(notSigned); } catch (Exception ex) { err = ex.Message; }
            log.Add("INFO notepad.exe (каталожная подпись Windows, без своей): " + (err ?? "принят"));
        }
        catch (Exception ex) { log.Add("FAIL " + ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            if (path != null) try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
        File.WriteAllLines(outFile, log);
    }
}
