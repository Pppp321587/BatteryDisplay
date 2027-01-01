using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BatteryDisplay.Services;

/// <summary>从 GitHub Releases 解析出的可用更新信息。</summary>
public sealed class UpdateInfo
{
    /// <summary>远端版本号（不带前导 v，如 1.0.1）。</summary>
    public string Version { get; init; } = "";
    /// <summary>Release 的 tag 名（如 v1.0.1）。</summary>
    public string TagName { get; init; } = "";
    /// <summary>BatteryDisplay.exe 下载地址（browser_download_url）。</summary>
    public string AssetUrl { get; init; } = "";
    /// <summary>BatteryDisplay.exe.sha256 下载地址。</summary>
    public string Sha256Url { get; init; } = "";
    /// <summary>Release 更新说明（body）。</summary>
    public string Notes { get; init; } = "";
    /// <summary>仅在手动检查时可能为 true：该版本被用户忽略过（自动检查不会返回它）。</summary>
    public bool IsIgnored { get; init; }
}

/// <summary>
/// 自动更新检查（仅访问 GitHub Releases API）：
/// - 启动后延迟 30 秒首次自动检查，之后每 6 小时一次；
/// - 自动检查要求 UpdateSettings.AutoCheckUpdates 为 true 且距上次自动检查 ≥ 4 小时；
/// - 手动检查忽略上述设置与间隔（仅 30 秒防抖），且不过滤「已忽略」版本（只标注 IsIgnored）；
/// - 所有网络/解析异常都吞掉并写入 %LOCALAPPDATA%\BatteryDisplay\update.log，不影响启动与电量刷新。
/// </summary>
public static class UpdateService
{
    public const string GitHubOwner = "Pppp321587";
    public const string GitHubRepo = "BatteryDisplay";
    public const string ApiLatestRelease = "https://api.github.com/repos/Pppp321587/BatteryDisplay/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/Pppp321587/BatteryDisplay/releases";

    private const string ExeAssetName = "BatteryDisplay.exe";
    private const string ShaAssetName = "BatteryDisplay.exe.sha256";
    private static readonly string[] AllowedDownloadHosts =
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "api.github.com",
    };

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AutoCheckEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan MinAutoCheckGap = TimeSpan.FromHours(4);
    private static readonly TimeSpan DismissDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan ManualDebounce = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly object LogLock = new();
    private static readonly object ManualLock = new();
    private static DateTime _lastManualCheckUtc = DateTime.MinValue;
    private static bool _started;
    private static CancellationTokenSource? _cts;

    /// <summary>自动检查发现新版本时触发（已回到 UI 线程）。P3 在此弹出更新确认窗口/托盘气泡。</summary>
    public static event Action<UpdateInfo>? UpdateAvailable;

    /// <summary>当前已发现但尚未处理（未更新/未忽略/未以后再说）的新版本；用于托盘菜单显示「发现新版本」及静默自启后的延迟提示。</summary>
    public static UpdateInfo? PendingUpdate { get; private set; }

    /// <summary>最近一次检查的简要结果（写日志/手动检查无更新时托盘提示用）。</summary>
    public static string LastCheckMessage { get; private set; } = "";

    public static void SetPendingUpdate(UpdateInfo info) => PendingUpdate = info;

    public static void ClearPendingUpdate() => PendingUpdate = null;

    public static string LogPath
    {
        get
        {
            try
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BatteryDisplay",
                    "update.log");
            }
            catch
            {
                return Path.Combine(AppContext.BaseDirectory, "update.log");
            }
        }
    }

    /// <summary>追加写更新日志（失败静默）。</summary>
    public static void Log(string message)
    {
        try
        {
            var path = LogPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (LogLock)
            {
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BatteryDisplay-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    // ── 版本读取与比较 ──────────────────────────────────────────────

    /// <summary>当前程序版本：优先 AssemblyInformationalVersion，其次 exe 的 FileVersion；统一归一化为四段。</summary>
    public static Version GetCurrentVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (TryParseVersion(informational, out var version)) return version;

            // 单文件发布下 Assembly.Location 为空，改读当前进程 exe 的 FileVersion；
            // 通过 dotnet 运行（开发/测试）时 ProcessPath 是 dotnet.exe，不采用其版本
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(processPath)
                && File.Exists(processPath)
                && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var fileVersion = FileVersionInfo.GetVersionInfo(processPath).FileVersion;
                if (TryParseVersion(fileVersion, out version)) return version;
            }
        }
        catch { }
        return new Version(0, 0, 0, 0);
    }

    public static string GetCurrentVersionText() => FormatVersion(GetCurrentVersion());

    /// <summary>
    /// 解析版本字符串：去掉前导 v 与 +commit 后缀，按 System.Version 解析并归一化为四段（缺省段补 0），
    /// 避免 "1.0.0"（三段）与 FileVersion "1.0.0.0"（四段）直接比较时大小关系出错。
    /// </summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        s = s.TrimStart('v', 'V');
        if (!Version.TryParse(s, out var parsed)) return false;
        version = new Version(
            Math.Max(parsed.Major, 0),
            Math.Max(parsed.Minor, 0),
            Math.Max(parsed.Build, 0),
            Math.Max(parsed.Revision, 0));
        return true;
    }

    public static string FormatVersion(Version version)
    {
        if (version.Revision > 0)
            return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
        return $"{version.Major}.{version.Minor}.{version.Build}";
    }

    // ── 检查逻辑 ────────────────────────────────────────────────────

    /// <summary>
    /// 检查最新 Release。isManual=true 用于手动「检查更新」：不过滤已忽略/已推迟版本，只设置 IsIgnored 标记。
    /// 任何异常都在内部吞掉写日志并返回 null。
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(bool isManual, CancellationToken ct = default)
    {
        try
        {
            var local = GetCurrentVersion();
            Log($"开始检查更新（{(isManual ? "手动" : "自动")}，当前版本 v{FormatVersion(local)}）");

            using var response = await Http.GetAsync(ApiLatestRelease, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var resetLocal = TryGetRateLimitReset(response);
                if ((statusCode == 403 || statusCode == 429) && resetLocal.HasValue)
                {
                    var reset = resetLocal.Value;
                    LastCheckMessage = reset > DateTime.Now
                        ? $"GitHub 接口暂时限流，请稍后再试（预计 {reset:HH:mm} 后恢复）"
                        : "GitHub 接口暂时限流，请稍后再试";
                    Log($"检查更新失败：HTTP {statusCode} {response.ReasonPhrase}（匿名 API 限额已用完，预计 {reset:yyyy-MM-dd HH:mm:ss} 恢复）");
                }
                else
                {
                    LastCheckMessage = $"检查更新失败：HTTP {statusCode} {response.ReasonPhrase}";
                    Log(LastCheckMessage);
                }
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var info = EvaluateReleaseJson(json, isManual, local, DateTime.UtcNow, out var skipReason);
            if (info == null)
            {
                LastCheckMessage = skipReason ?? "无可用更新";
                Log("检查更新：" + LastCheckMessage);
                return null;
            }

            LastCheckMessage = $"发现新版本 v{info.Version}";
            Log($"发现新版本 v{info.Version}（当前 v{FormatVersion(local)}），exe={info.AssetUrl}，sha256={info.Sha256Url}"
                + (info.IsIgnored ? "（该版本已被忽略，手动检查仍显示）" : ""));
            return info;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LastCheckMessage = "检查更新已取消";
            Log(LastCheckMessage);
            return null;
        }
        catch (Exception ex)
        {
            LastCheckMessage = $"检查更新失败：{ex.GetType().Name}: {ex.Message}";
            Log($"检查更新异常：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 纯逻辑：解析 /releases/latest 的 JSON 并按版本、忽略版本、24 小时「以后再说」规则评估。
    /// 返回 null 时 skipReason 说明原因（写日志用）。
    /// </summary>
    internal static UpdateInfo? EvaluateReleaseJson(
        string json,
        bool isManual,
        Version localVersion,
        DateTime utcNow,
        out string? skipReason)
    {
        skipReason = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                skipReason = "响应不是 JSON 对象";
                return null;
            }

            var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString() ?? ""
                : "";
            if (!TryParseVersion(tag, out var remote))
            {
                skipReason = $"无法解析 tag_name：{tag}";
                return null;
            }

            var versionText = FormatVersion(remote);
            if (remote <= localVersion)
            {
                skipReason = $"已是最新（远端 v{versionText}，本地 v{FormatVersion(localVersion)}）";
                return null;
            }

            string exeUrl = "";
            string shaUrl = "";
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = asset.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString() ?? ""
                        : "";
                    var url = asset.TryGetProperty("browser_download_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                        ? urlEl.GetString() ?? ""
                        : "";
                    if (name.Equals(ExeAssetName, StringComparison.OrdinalIgnoreCase))
                        exeUrl = url;
                    else if (name.Equals(ShaAssetName, StringComparison.OrdinalIgnoreCase))
                        shaUrl = url;
                }
            }
            if (string.IsNullOrEmpty(exeUrl) || string.IsNullOrEmpty(shaUrl))
            {
                skipReason = $"Release v{versionText} 缺少资产（{ExeAssetName} 或 {ShaAssetName}）";
                return null;
            }
            if (!IsAllowedDownloadUrl(exeUrl) || !IsAllowedDownloadUrl(shaUrl))
            {
                skipReason = $"Release v{versionText} 的资产 URL 不在允许的 GitHub 域名内";
                return null;
            }

            // 忽略版本：只针对特定版本号；之后发布更高版本自动恢复提示
            bool ignoredVersion = TryParseVersion(UpdateSettings.IgnoredUpdateVersion, out var ignored)
                                  && ignored == remote;
            if (!isManual)
            {
                if (ignoredVersion)
                {
                    skipReason = $"v{versionText} 已被忽略，自动检查跳过";
                    return null;
                }

                // 「以后再说」：同一版本 24 小时内仅自动检查跳过；手动检查不受影响
                if (UpdateSettings.DismissedVersion.Length > 0
                    && TryParseVersion(UpdateSettings.DismissedVersion, out var dismissed)
                    && dismissed == remote
                    && TryParseUtc(UpdateSettings.DismissedAtUtc, out var dismissedAt)
                    && utcNow >= dismissedAt
                    && utcNow - dismissedAt < DismissDuration)
                {
                    skipReason = $"v{versionText} 在 24 小时内已选择「以后再说」，自动检查跳过";
                    return null;
                }
            }

            var notes = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? bodyEl.GetString() ?? ""
                : "";

            return new UpdateInfo
            {
                Version = versionText,
                TagName = tag,
                AssetUrl = exeUrl,
                Sha256Url = shaUrl,
                Notes = notes,
                IsIgnored = isManual && ignoredVersion,
            };
        }
        catch (JsonException ex)
        {
            skipReason = "解析 Release JSON 失败：" + ex.Message;
            return null;
        }
        catch (Exception ex)
        {
            skipReason = $"评估 Release 失败：{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>从 GitHub API 响应头读取匿名 API 限流重置时间（剩余额度为 0 时返回本地时间）。</summary>
    private static DateTime? TryGetRateLimitReset(HttpResponseMessage response)
    {
        try
        {
            if (response.Headers.TryGetValues("x-ratelimit-remaining", out var remainingValues)
                && string.Equals(remainingValues.FirstOrDefault()?.Trim(), "0", StringComparison.Ordinal)
                && response.Headers.TryGetValues("x-ratelimit-reset", out var resetValues)
                && long.TryParse(resetValues.FirstOrDefault()?.Trim(), out var unixSeconds)
                && unixSeconds > 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
            }
        }
        catch { }
        return null;
    }

    private static bool IsAllowedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var host in AllowedDownloadHosts)
        {
            if (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool TryParseUtc(string? text, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return false;
        utc = dto.UtcDateTime;
        return true;
    }

    // ── 触发与调度 ──────────────────────────────────────────────────

    /// <summary>
    /// 启动自动检查调度：启动 30 秒后首次检查，之后每 6 小时一次（后台任务，不阻塞 UI）。
    /// 需在 App 启动时调用一次。
    /// </summary>
    public static void StartAutoCheck()
    {
        if (_started) return;
        _started = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        Log("自动检查已启动：启动 30 秒后首次检查，之后每 6 小时（自动检查间隔 ≥ 4 小时）");

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartupDelay, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    await RunAutoCheckOnceAsync(token).ConfigureAwait(false);
                    try
                    {
                        await Task.Delay(AutoCheckEvery, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log("自动检查调度异常：" + ex.GetType().Name + ": " + ex.Message);
            }
        });
    }

    public static void StopAutoCheck()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private static async Task RunAutoCheckOnceAsync(CancellationToken ct)
    {
        try
        {
            if (!UpdateSettings.AutoCheckUpdates)
            {
                Log("自动检查更新已在设置中关闭，跳过本次检查");
                return;
            }

            var now = DateTime.UtcNow;
            if (TryParseUtc(UpdateSettings.LastAutoCheckUtc, out var lastUtc)
                && now >= lastUtc
                && now - lastUtc < MinAutoCheckGap)
            {
                Log($"距上次自动检查不足 4 小时（上次 {lastUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}），跳过本次检查");
                return;
            }

            // 发起请求前先记录时间：即使失败/限流也遵守 ≥ 4 小时间隔，避免耗尽 GitHub 匿名 API 配额
            UpdateSettings.LastAutoCheckUtc = now.ToString("o");
            UpdateSettings.Save();

            var info = await CheckAsync(isManual: false, ct).ConfigureAwait(false);
            if (info != null)
            {
                PendingUpdate = info;
                RaiseUpdateAvailable(info);
            }
        }
        catch (Exception ex)
        {
            Log("自动检查异常：" + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 手动「检查更新」入口（忽略自动检查开关与 4 小时间隔，仅 30 秒防抖）。
    /// 不分发 UpdateAvailable 事件，由调用方直接使用返回值弹出确认界面。
    /// </summary>
    public static async Task<UpdateInfo?> CheckManualAsync(CancellationToken ct = default)
    {
        lock (ManualLock)
        {
            var now = DateTime.UtcNow;
            if (now >= _lastManualCheckUtc && now - _lastManualCheckUtc < ManualDebounce)
            {
                LastCheckMessage = "操作过于频繁，请稍后再试";
                Log("手动检查更新过于频繁（30 秒防抖），忽略本次请求");
                return null;
            }
            _lastManualCheckUtc = now;
        }
        return await CheckAsync(isManual: true, ct).ConfigureAwait(false);
    }

    private static void RaiseUpdateAvailable(UpdateInfo info)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted)
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try { UpdateAvailable?.Invoke(info); }
                    catch (Exception ex) { Log("UpdateAvailable 订阅者异常：" + ex.Message); }
                }));
            }
            else
            {
                UpdateAvailable?.Invoke(info);
            }
        }
        catch (Exception ex)
        {
            Log("通知 UI 失败：" + ex.Message);
        }
    }

    // ── P2：下载校验 + 独立更新器原地替换 ──────────────────────────

    private const string EmbeddedUpdaterResourceName = "BatteryDisplay.Updater.exe";

    private static readonly HttpClient DownloadHttp = CreateDownloadHttpClient();

    private static string LocalDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BatteryDisplay");

    /// <summary>下载目录：%LOCALAPPDATA%\BatteryDisplay\update</summary>
    public static string UpdateDirectory => Path.Combine(LocalDataDirectory, "update");
    public static string DownloadedExePath => Path.Combine(UpdateDirectory, "BatteryDisplay.new.exe");
    public static string DownloadedShaPath => Path.Combine(UpdateDirectory, "BatteryDisplay.exe.sha256");
    /// <summary>更新器释放目录：%LOCALAPPDATA%\BatteryDisplay\updater</summary>
    public static string UpdaterDirectory => Path.Combine(LocalDataDirectory, "updater");
    public static string UpdaterExePath => Path.Combine(UpdaterDirectory, "Updater.exe");

    private static HttpClient CreateDownloadHttpClient()
    {
        // 下载几十 MB 的 exe，不能用 API 检查用的 10 秒超时；用户取消用 CancellationToken
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BatteryDisplay-Updater");
        return client;
    }

    /// <summary>解析 .sha256 文件内容：取第一个 64 位十六进制 token（大小写不敏感）。</summary>
    internal static bool TryParseSha256(string? text, out string expectedLower)
    {
        expectedLower = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim().TrimStart('\uFEFF').Trim();
        var token = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (token.Length != 64) return false;
        foreach (var c in token)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        expectedLower = token.ToLowerInvariant();
        return true;
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>校验文件 SHA256（大小写不敏感）；actualLower 始终返回实际哈希。文件不存在返回 false。</summary>
    internal static bool VerifyFileSha256(string filePath, string expectedHex, out string actualLower)
    {
        actualLower = "";
        try
        {
            if (!File.Exists(filePath)) return false;
            actualLower = ComputeFileSha256(filePath);
            return string.Equals(actualLower, expectedHex?.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// 下载新版本 exe 与 .sha256，校验 SHA256；失败/取消/不一致都会删除下载文件并返回 false，绝不留下可执行文件。
    /// 下载在后台异步进行，progress 报告 0~100 百分比。
    /// </summary>
    public static async Task<bool> DownloadAndVerifyAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var exePath = DownloadedExePath;
        var shaPath = DownloadedShaPath;
        try
        {
            if (!IsAllowedDownloadUrl(info.AssetUrl) || !IsAllowedDownloadUrl(info.Sha256Url))
            {
                Log("下载失败：资产 URL 不在允许的 GitHub 域名内");
                return false;
            }

            Directory.CreateDirectory(UpdateDirectory);
            SafeDelete(exePath);
            SafeDelete(shaPath);
            Log($"开始下载更新 v{info.Version}：{info.AssetUrl}");

            string shaText;
            using (var shaResp = await DownloadHttp.GetAsync(info.Sha256Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!shaResp.IsSuccessStatusCode)
                {
                    Log($"下载 sha256 失败：HTTP {(int)shaResp.StatusCode} {shaResp.ReasonPhrase}");
                    return false;
                }
                var finalUri = shaResp.RequestMessage?.RequestUri?.ToString() ?? "";
                if (!IsAllowedDownloadUrl(finalUri))
                {
                    Log("下载 sha256 失败：重定向域名不在允许列表：" + finalUri);
                    return false;
                }
                shaText = await shaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            if (!TryParseSha256(shaText, out var expectedSha))
            {
                Log("下载 sha256 失败：文件内容格式无效");
                return false;
            }
            Log("期望 SHA256：" + expectedSha);

            long total = 0;
            long received = 0;
            double lastReported = -1;
            using (var resp = await DownloadHttp.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    Log($"下载 exe 失败：HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                    return false;
                }
                var finalUri = resp.RequestMessage?.RequestUri?.ToString() ?? "";
                if (!IsAllowedDownloadUrl(finalUri))
                {
                    Log("下载 exe 失败：重定向域名不在允许列表：" + finalUri);
                    SafeDelete(exePath);
                    SafeDelete(shaPath);
                    return false;
                }

                total = resp.Content.Headers.ContentLength ?? 0;
                using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var output = new FileStream(exePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0)
                    {
                        var pct = Math.Min(100.0, received * 100.0 / total);
                        if (pct - lastReported >= 0.5 || pct >= 100.0)
                        {
                            lastReported = pct;
                            progress?.Report(pct);
                        }
                    }
                }
            }
            Log($"下载完成：{received} 字节" + (total > 0 ? $"（HTTP 声明 {total} 字节）" : ""));
            if (total > 0 && received != total)
            {
                Log("下载失败：文件大小与服务器声明不一致");
                SafeDelete(exePath);
                SafeDelete(shaPath);
                return false;
            }
            progress?.Report(100);

            if (!VerifyFileSha256(exePath, expectedSha, out var actualSha))
            {
                Log($"SHA256 校验失败：期望 {expectedSha}，实际 {actualSha}，已删除下载文件");
                SafeDelete(exePath);
                SafeDelete(shaPath);
                return false;
            }
            Log($"SHA256 校验通过：{actualSha}");
            SafeDelete(shaPath);
            return true;
        }
        catch (OperationCanceledException)
        {
            Log("下载已取消，已删除临时文件");
            SafeDelete(exePath);
            SafeDelete(shaPath);
            return false;
        }
        catch (Exception ex)
        {
            Log($"下载异常：{ex.GetType().Name}: {ex.Message}");
            SafeDelete(exePath);
            SafeDelete(shaPath);
            return false;
        }
    }

    /// <summary>
    /// 把内嵌的 Updater.exe 释放到 %LOCALAPPDATA%\BatteryDisplay\updater\Updater.exe；
    /// 已存在且内容（SHA256）与内嵌版本一致则复用。失败返回 null 并写日志。
    /// </summary>
    public static string? EnsureUpdaterExtracted()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(EmbeddedUpdaterResourceName);
            if (stream == null)
            {
                Log($"释放更新器失败：内嵌资源 {EmbeddedUpdaterResourceName} 不存在（需先发布 Updater 再发布主程序）");
                return null;
            }
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            var embeddedHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            Directory.CreateDirectory(UpdaterDirectory);
            if (File.Exists(UpdaterExePath))
            {
                try
                {
                    var existingHash = ComputeFileSha256(UpdaterExePath);
                    if (existingHash.Equals(embeddedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        Log("更新器已存在且与内嵌版本一致，复用：" + UpdaterExePath);
                        return UpdaterExePath;
                    }
                    Log("现有更新器与内嵌版本不一致，重新释放");
                }
                catch (Exception ex)
                {
                    Log("读取现有更新器失败，重新释放：" + ex.Message);
                }
            }

            var tmp = UpdaterExePath + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, UpdaterExePath, overwrite: true);
            Log($"已释放更新器：{UpdaterExePath}（{bytes.Length} 字节，SHA256 {embeddedHash}）");
            return UpdaterExePath;
        }
        catch (Exception ex)
        {
            Log("释放更新器失败：" + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 启动独立更新器（参数：--pid --target --source --restart [--autostart]）。
    /// 启动成功后调用方应立刻退出主程序（Application.Current.Shutdown()），由更新器等待退出后原地替换并重启。
    /// 失败返回 false 并给出 error（调用方提示用户且不退出主程序）。
    /// </summary>
    public static bool LaunchUpdater(string updaterExePath, string downloadedExePath, out string? error)
    {
        error = null;
        try
        {
            var target = Environment.ProcessPath;
            if (string.IsNullOrEmpty(target) || !File.Exists(target))
            {
                error = "无法确定当前程序路径";
                Log("启动更新器失败：" + error);
                return false;
            }
            // 开发运行（dotnet run / 测试宿主）时 ProcessPath 不是 BatteryDisplay.exe，禁止替换，避免误覆盖其他程序
            if (!Path.GetFileName(target).Equals("BatteryDisplay.exe", StringComparison.OrdinalIgnoreCase))
            {
                error = "当前不是独立发布的 BatteryDisplay.exe，开发运行模式下不执行自动替换";
                Log("启动更新器失败：" + error + "（Path=" + target + "）");
                return false;
            }
            if (!File.Exists(downloadedExePath))
            {
                error = "未找到已下载的新版本文件";
                Log("启动更新器失败：" + error);
                return false;
            }
            if (!File.Exists(updaterExePath))
            {
                error = "未找到更新器程序";
                Log("启动更新器失败：" + error);
                return false;
            }

            var autostart = Environment.GetCommandLineArgs().Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
            var psi = new ProcessStartInfo
            {
                FileName = updaterExePath,
                WorkingDirectory = Path.GetDirectoryName(updaterExePath) ?? "",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add("--target");
            psi.ArgumentList.Add(target);
            psi.ArgumentList.Add("--source");
            psi.ArgumentList.Add(downloadedExePath);
            psi.ArgumentList.Add("--restart");
            if (autostart) psi.ArgumentList.Add("--autostart");

            var process = Process.Start(psi);
            if (process == null)
            {
                error = "无法启动更新器进程";
                Log("启动更新器失败：" + error);
                return false;
            }
            Log($"已启动更新器（PID {process.Id}）：等待主程序（PID {Environment.ProcessId}）退出后替换 {target} 并重启，autostart={autostart}");
            return true;
        }
        catch (Exception ex)
        {
            error = "启动更新器异常：" + ex.Message;
            Log("启动更新器失败：" + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>P2/P3 串联：下载校验 → 释放并启动 Updater。Success 时调用方应立刻 Shutdown 主程序。</summary>
    public sealed class UpdateInstallResult
    {
        public bool Success { get; init; }
        public bool Canceled { get; init; }
        public string Error { get; init; } = "";
    }

    public static async Task<UpdateInstallResult> DownloadAndStartUpdaterAsync(
        UpdateInfo info,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            if (!await DownloadAndVerifyAsync(info, progress, ct).ConfigureAwait(false))
            {
                return new UpdateInstallResult { Canceled = ct.IsCancellationRequested, Error = ct.IsCancellationRequested ? "已取消" : "下载或校验失败，详情见 update.log" };
            }
            var updater = EnsureUpdaterExtracted();
            if (updater == null)
                return new UpdateInstallResult { Error = "释放更新器失败，详情见 update.log" };
            if (!LaunchUpdater(updater, DownloadedExePath, out var error))
                return new UpdateInstallResult { Error = error ?? "启动更新器失败" };
            return new UpdateInstallResult { Success = true };
        }
        catch (Exception ex)
        {
            Log("准备更新异常：" + ex.GetType().Name + ": " + ex.Message);
            return new UpdateInstallResult { Error = "准备更新异常：" + ex.Message };
        }
    }
}
