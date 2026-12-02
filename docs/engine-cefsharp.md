# Переход на свой Chromium (CefSharp): результаты проверки

Проверено 2 декабря 2026 на пробном браузере `proto/CefProto` (CefSharp 156.0.300, Chromium 156.0.8078.96).

## Что работает

| Что нужно LiteBrowser | Как в WebView2 | Как в CefSharp | Итог |
|---|---|---|---|
| Свои страницы `https://lite.home/` | `SetVirtualHostNameToFolderMapping` / перехват | `RegisterScheme` + `ISchemeHandlerFactory` | ✅ |
| Скрипт до загрузки страницы | `AddScriptToExecuteOnDocumentCreatedAsync` | DevTools `Page.addScriptToEvaluateOnNewDocument` (нужен `Page.enable`) | ✅ |
| Сообщения страница ↔ браузер | `WebMessageReceived` / `PostWebMessageAsJson` | `CefSharp.PostMessage` / `JavascriptMessageReceived`, ответ через `EvaluateScriptAsync` | ✅ |
| Блокировка рекламы | `WebResourceRequested` | `IRequestHandler` → `OnBeforeResourceLoad` → `Cancel` | ✅ (даже удобнее) |
| Контейнеры (свои cookies) | Профили `ProfileName` | `RequestContext` со своим `CachePath` | ✅ |
| Снимок страницы (превью вкладок) | `CapturePreviewAsync` | `CaptureScreenshotAsync` | ✅ |
| DevTools-протокол | `CallDevToolsProtocolMethodAsync` | `GetDevToolsClient()` / `ExecuteDevToolsMethodAsync` | ✅ |
| Расширения Chrome (MV3, content scripts) | `AddBrowserExtensionAsync` | Только стиль Chrome + `--load-extension`; управлять (список, удаление, всплывающие окна) из кода нельзя | ⚠️ частично |

Запуск движка — около 0,2–0,7 с.

## Что не работает (главное)

| Проверка | Результат | Что сломается |
|---|---|---|
| H.264 (`avc1`) | **нет** | VK Видео, Rutube, Twitch, X/Twitter, Instagram, большинство новостных плееров |
| AAC | **нет** | Звук во многих тех же видео, часть радио и подкастов |
| HEVC | нет | — |
| Widevine (DRM) | **нет** (`NotSupportedError`) | Яндекс Музыка, Spotify, Кинопоиск, Netflix, Okko и т. п. — а значит и мини-плеер для них |
| VP9, AV1, Opus | есть | YouTube работает |

Готовые сборки CEF/CefSharp выходят **без проприетарных кодеков и без Widevine**. Включить их можно только своей сборкой Chromium:

- H.264/AAC — флаг `proprietary_codecs=true ffmpeg_branding=Chrome`. Сборка Chromium — ~100 ГБ на диске и несколько часов на мощном компьютере **на каждое обновление Chromium** (раз в 4–6 недель). Плюс за распространение H.264/AAC формально нужны патентные лицензии.
- Widevine — нужна подпись VMP по договору с Google; маленькому проекту её фактически не дают.

У WebView2 всё это есть (движок Edge: H.264, AAC, HEVC с расширением, Widevine и PlayReady).

## Размер

- Папка с движком: **410 МБ**, 246 файлов (`libcef.dll` — 281 МБ).
- В ZIP: **180 МБ**. Один exe, как сейчас, сделать нельзя — нужна папка или установщик.
- Для сравнения: сейчас small — 13,5 МБ, full — 72 МБ, ZIP с WebView2 — 652 МБ.

## Сколько работы

WebView2 используется примерно в 440 местах в 18,4 тыс. строк кода (больше всего — самотесты, `MainForm.cs`, `MainForm.Media.cs`, `SidePanel.cs`, расширения). Разумный путь:

1. Спрятать движок за свою прослойку (`IWebEngine` / `WebPage`) и перевести на неё весь код, оставаясь на WebView2. Браузер всё это время работает и выходит как обычно.
2. Написать реализацию прослойки на CefSharp.
3. Сделать CefSharp отдельной сборкой, а WebView2 оставить запасным вариантом на несколько версий.

Это несколько недель. Дальше — обязательные выпуски с каждым обновлением CefSharp (дыры в Chromium закрываем сами, Windows за нас больше не обновит).

## Вывод

С готовым CefSharp браузер потеряет видео на большинстве сайтов кроме YouTube и всю музыку и кино с защитой. Своя сборка Chromium с кодеками — большая постоянная инфраструктура, а Widevine всё равно не получить.

Варианты:

- **A. Остаться на WebView2** (рекомендую). Проблему «нет WebView2» уже закрывают автоустановка (3.9.4) и ZIP со встроенным движком.
- **B. CefSharp как дополнительная сборка** «для тех, у кого WebView2 никак не ставится», с честной пометкой: видео только YouTube, без Яндекс Музыки и т. п.
- **C. Полный переход на CefSharp со своей сборкой Chromium** (кодеки есть, Widevine нет). Нужен компьютер для сборки и время на каждое обновление.
