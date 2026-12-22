using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MC_Launcher_Revival;

/// <summary>
/// 下载源映射（仿 PCL 社区版的三级回退）：
/// 官方地址 → BMCLAPI（两个域名）→ MirrorZ（教育网镜像，maven / 资产）。
/// 默认国内镜像优先、官方兜底；<see cref="PreferOfficial"/> 可切换成官方优先。
/// 元数据（版本清单 / 版本 JSON / Fabric meta / Forge / NeoForge）也走同一套映射。
/// </summary>
internal static class DlSources
{
    public const string Bmclapi2 = "bmclapi2.bangbang93.com";
    public const string Bmclapi1 = "bmclapi.bangbang93.com";
    public const string MirrorZHost = "mirrors.cernet.edu.cn";
    public const int MirrorZMaxAttempts = 10;

    /// <summary>true = 官方源优先；默认 false（国内镜像优先）。</summary>
    public static bool PreferOfficial { get; set; }

    public static bool IsBmclapi(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Host.Equals(Bmclapi2, StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals(Bmclapi1, StringComparison.OrdinalIgnoreCase));

    /// <summary>给一个地址生成候选列表：镜像（BMCLAPI 两台 / MCIM / MirrorZ 由调用方另试）+ 官方。</summary>
    public static IReadOnlyList<string> Candidates(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return new[] { url };

        string path = uri.PathAndQuery;
        var mirrors = new List<string>();
        switch (uri.Host.ToLowerInvariant())
        {
            case "libraries.minecraft.net":
                mirrors.Add($"https://{Bmclapi2}/maven{path}");
                mirrors.Add($"https://{Bmclapi1}/maven{path}");
                break;
            case "resources.download.minecraft.net":
                mirrors.Add($"https://{Bmclapi2}/assets{path}");
                mirrors.Add($"https://{Bmclapi1}/assets{path}");
                break;
            case "piston-meta.mojang.com":
            case "piston-data.mojang.com":
            case "launchermeta.mojang.com":
            case "launcher.mojang.com":
                mirrors.Add($"https://{Bmclapi2}{path}");
                mirrors.Add($"https://{Bmclapi1}{path}");
                break;
            case "maven.minecraftforge.net":
            case "files.minecraftforge.net":
                mirrors.Add($"https://{Bmclapi2}/maven{path}");
                mirrors.Add($"https://{Bmclapi1}/maven{path}");
                break;
            case "maven.neoforged.net":
                if (path.StartsWith("/releases/", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = path["/releases".Length..];
                    mirrors.Add($"https://{Bmclapi2}/maven{rest}");
                    mirrors.Add($"https://{Bmclapi1}/maven{rest}");
                }
                break;
            case "meta.fabricmc.net":
                mirrors.Add($"https://{Bmclapi2}/fabric-meta{path}");
                mirrors.Add($"https://{Bmclapi1}/fabric-meta{path}");
                break;
            case "api.modrinth.com":
                mirrors.Add($"https://mod.mcimirror.top/modrinth{path}");
                break;
        }

        var ordered = new List<string>();
        if (PreferOfficial)
        {
            ordered.Add(url);
            ordered.AddRange(mirrors);
        }
        else
        {
            ordered.AddRange(mirrors);
            ordered.Add(url);
        }
        return ordered.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>BMCLAPI 地址对应的 MirrorZ 兜底（nth=0..9）。只支持 maven / libraries / assets 这三类路径。</summary>
    public static IEnumerable<string> MirrorZUrls(string bmclapiUrl)
    {
        if (!Uri.TryCreate(bmclapiUrl, UriKind.Absolute, out var uri)) yield break;
        if (!uri.Host.Equals(Bmclapi2, StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals(Bmclapi1, StringComparison.OrdinalIgnoreCase)) yield break;

        string path = uri.AbsolutePath;
        if (path.StartsWith("/maven/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/libraries/", StringComparison.OrdinalIgnoreCase))
        {
            int slash = path.IndexOf('/', 1);
            if (slash < 0) yield break;
            path = path[slash..];
        }
        else if (!path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        for (int nth = 0; nth < MirrorZMaxAttempts; nth++)
            yield return $"https://{MirrorZHost}/bmclapi{path}?nth={nth}";
    }
}

public partial class MainWindow
{
    /// <summary>下载专用 HttpClient：无限总超时（每一段读取单独超时），与元数据用的 Http 分开。</summary>
    private static HttpClient DownloadHttp = CreateDownloadHttp();

    /// <summary>代理地址（http:// 或 socks5://）；空 = 用系统代理。</summary>
    private static string? _proxyUrl;

    private static SocketsHttpHandler NewNetHandler()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };
        if (!string.IsNullOrWhiteSpace(_proxyUrl) && Uri.TryCreate(_proxyUrl, UriKind.Absolute, out var proxyUri))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxyUri);
        }
        return handler;
    }

    private static HttpClient CreateDownloadHttp()
    {
        var http = new HttpClient(NewNetHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
        return http;
    }

    private static HttpClient CreateJavaHttp()
    {
        var http = new HttpClient(NewNetHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
        return http;
    }

    /// <summary>设置里的代理变了就重建三个 HttpClient（代理只能在创建 handler 时定）。</summary>
    private static void ApplyProxySetting(string? proxy)
    {
        _proxyUrl = string.IsNullOrWhiteSpace(proxy) ? null : proxy.Trim();
        try
        {
            DownloadHttp = new HttpClient(NewNetHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            DownloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
            Http = new HttpClient(NewNetHandler()) { Timeout = TimeSpan.FromMinutes(5) };
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
            JavaHttp = new HttpClient(NewNetHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            JavaHttp.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
        }
        catch { }
    }

    /// <summary>读 settings.json 的网络相关项：代理、下载源优先级。</summary>
    private void LoadNetworkSettings()
    {
        string? proxy = null;
        bool preferOfficial = false;
        try
        {
            if (File.Exists(SettingsPath))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(SettingsPath));
                var r = d.RootElement;
                if (r.TryGetProperty("proxy", out var px) && px.ValueKind == JsonValueKind.String) proxy = px.GetString();
                if (r.TryGetProperty("preferOfficial", out var po)) preferOfficial = po.ValueKind == JsonValueKind.True;
                if (r.TryGetProperty("skipSounds", out var ss)) _skipSounds = ss.ValueKind == JsonValueKind.True;
            }
        }
        catch { }
        DlSources.PreferOfficial = preferOfficial;
        ApplyProxySetting(proxy);
    }

    // 每个下载源（主机）同时最多这么多条连接，避免把某个镜像打到限流。
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> HostGates = new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim HostGateFor(string url)
    {
        string host = "unknown";
        try { host = new Uri(url).Host; } catch { }
        int limit = Math.Clamp(Environment.ProcessorCount * 2, 4, 12);
        return HostGates.GetOrAdd(host, _ => new SemaphoreSlim(limit, limit));
    }

    private static string ShortHost(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    // ── 下载源打分（和旧版 sources.json 兼容：按 host 记分） ──────────────────────
    private static readonly Dictionary<string, int> _sourceScore = new(StringComparer.OrdinalIgnoreCase);
    private static bool _sourceScoreLoaded;
    private static readonly object ScoreLock = new();
    private static DateTime _lastScoreSave = DateTime.MinValue;

    private static string SourceKey(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    private static void LoadSourceScore()
    {
        lock (ScoreLock)
        {
            if (_sourceScoreLoaded) return;
            _sourceScoreLoaded = true;
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XLauncher", "sources.json");
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        _sourceScore.Clear();
                        foreach (var kv in loaded) _sourceScore[kv.Key] = kv.Value;
                    }
                }
            }
            catch { }
        }
    }

    private static void SaveSourceScore()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XLauncher");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "sources.json"), JsonSerializer.Serialize(_sourceScore));
        }
        catch { }
    }

    private static void ScoreSource(string url, bool ok)
    {
        LoadSourceScore();
        lock (ScoreLock)
        {
            string key = SourceKey(url);
            _sourceScore.TryGetValue(key, out int score);
            _sourceScore[key] = Math.Clamp(score + (ok ? 2 : -3), -20, 20);
            // 每个资源成功都写盘会把老机械盘拖死：5 秒内最多写一次。
            if (DateTime.UtcNow - _lastScoreSave > TimeSpan.FromSeconds(5))
            {
                _lastScoreSave = DateTime.UtcNow;
                SaveSourceScore();
            }
        }
    }

    private static IReadOnlyList<string> OrderCandidates(string url)
    {
        LoadSourceScore();
        var list = DlSources.Candidates(url);
        lock (ScoreLock)
        {
            return list.OrderByDescending(u =>
            {
                _sourceScore.TryGetValue(SourceKey(u), out int sc);
                return sc;
            }).ToList();
        }
    }

    // ── 元数据获取（带镜像回退） ─────────────────────────────────────────────────
    /// <summary>取元数据（JSON / XML / 文本），在官方与镜像之间自动回退。</summary>
    private async Task<byte[]> FetchBytesAsync(string url, int timeoutSeconds = 30)
    {
        Exception? last = null;
        foreach (string candidate in DbCandidates(url))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                using var resp = await DownloadHttp.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                resp.EnsureSuccessStatusCode();
                using var ms = new MemoryStream();
                await resp.Content.CopyToAsync(ms, cts.Token);
                return ms.ToArray();
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }
        throw new IOException("获取数据失败：" + url, last);
    }

    private async Task<string> FetchStringAsync(string url, int timeoutSeconds = 30)
        => System.Text.Encoding.UTF8.GetString(await FetchBytesAsync(url, timeoutSeconds));

    private static IReadOnlyList<string> DbCandidates(string url) => DlSources.Candidates(url);

    // ── 下载核心 ────────────────────────────────────────────────────────────────
    private async Task DownloadAndVerifyAsync(string url, string path, string? sha1, long? expectedSize)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            var fi = new FileInfo(path);
            // 快速通道：大小对得上就认为已存在，不再对每个文件重算 SHA-1。
            if (!expectedSize.HasValue || fi.Length == expectedSize.Value) return;
            File.Delete(path);
        }

        bool smallFile = expectedSize.HasValue && expectedSize.Value < 2 * 1024 * 1024;
        var gate = smallFile ? AssetSlots : DownloadSlots;
        await gate.WaitAsync();
        try
        {
            string temp = path + ".part";
            Interlocked.Increment(ref _dlTotalFiles);
            if (expectedSize.HasValue) Interlocked.Add(ref _dlTotalBytes, expectedSize.Value);
            _dlStage = "正在下载：" + Path.GetFileName(path);

            Exception? last = null;
            string? winning = null;
            foreach (string candidate in OrderCandidates(url))
            {
                var hostGate = HostGateFor(candidate);
                await hostGate.WaitAsync();
                try
                {
                    await DownloadFromSourceAsync(candidate, path, temp, sha1, expectedSize, CancellationToken.None);
                    winning = candidate;
                    break;
                }
                catch (Exception ex)
                {
                    last = ex;
                    ScoreSource(candidate, false);
                    Log($"下载源失败：{ShortHost(candidate)} → {Path.GetFileName(path)}：{ex.Message}");
                }
                finally
                {
                    hostGate.Release();
                }

                if (DlSources.IsBmclapi(candidate) && await TryMirrorZAsync(candidate, path, temp, sha1, expectedSize))
                {
                    winning = candidate;
                    break;
                }
            }

            if (winning == null) throw new IOException($"下载失败（官方源与镜像都试过了）：{Path.GetFileName(path)}", last);

            ScoreSource(winning, true);
            Interlocked.Increment(ref _dlDoneFiles);
            Interlocked.Add(ref _dlBytes, expectedSize ?? new FileInfo(path).Length);
        }
        finally { gate.Release(); }
    }

    /// <summary>在一个下载源上把文件取下来：大文件先试分段并发，不行再单线程。</summary>
    private async Task DownloadFromSourceAsync(string url, string dest, string temp, string? sha1, long? expectedSize, CancellationToken ct)
    {
        if (expectedSize is long size && size >= 4L * 1024 * 1024)
        {
            if (await TrySegmentedDownloadAsync(url, dest, temp, sha1, size, ct)) return;
        }
        await DownloadSequentialAsync(url, dest, temp, sha1, expectedSize, ct);
    }

    /// <summary>
    /// 分段并发下载（参照 PCL-CE 的 AdaptiveRangeDownloader 思路）：按 8 MB 分块、分段重试、读超时；
    /// 服务器不支持 Range 就返回 false 退回单线程。
    /// </summary>
    private async Task<bool> TrySegmentedDownloadAsync(string url, string dest, string temp, string? sha1, long size, CancellationToken ct)
    {
        try
        {
            using (var probe = new HttpRequestMessage(HttpMethod.Get, url))
            {
                probe.Headers.Range = new RangeHeaderValue(0, 0);
                using var probeResp = await DownloadHttp.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, ct);
                if (probeResp.StatusCode != HttpStatusCode.PartialContent) return false;
                if (probeResp.Content.Headers.ContentRange?.Length is long total && total > 0) size = total;
            }

            const long target = 8L * 1024 * 1024;
            int segCount = (int)Math.Min(1024L, Math.Max(1L, (size + target - 1) / target));
            int workers = Math.Max(1, Math.Min(Math.Clamp(Environment.ProcessorCount, 2, 4), segCount));

            var queue = new ConcurrentQueue<Segment>();
            for (int i = 0; i < segCount; i++)
            {
                long from = i * target;
                long to = Math.Min(size - 1, from + target - 1);
                queue.Enqueue(new Segment(from, to));
            }

            var parts = new ConcurrentDictionary<long, string>();
            Exception? failure = null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var workerTasks = new List<Task>();
            for (int i = 0; i < workers; i++)
            {
                workerTasks.Add(Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested && queue.TryDequeue(out var seg))
                    {
                        string part = $"{temp}.seg{seg.From}";
                        bool ok = false;
                        Exception? err = null;
                        for (int attempt = 1; attempt <= 3 && !ok; attempt++)
                        {
                            try
                            {
                                await DownloadRangeAsync(url, seg.From, seg.To, part, cts.Token);
                                ok = true;
                            }
                            catch (Exception ex)
                            {
                                err = ex;
                                TryDeleteFile(part);
                                if (attempt < 3 && !cts.IsCancellationRequested)
                                    await Task.Delay(300 * attempt, CancellationToken.None);
                            }
                        }
                        if (!ok)
                        {
                            failure = err;
                            cts.Cancel();
                            return;
                        }
                        parts[seg.From] = part;
                    }
                }));
            }

            await Task.WhenAll(workerTasks);
            if (failure != null) { CleanupSegmentedParts(temp); return false; }

            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                foreach (var kv in parts.OrderBy(k => k.Key))
                {
                    await using var input = File.OpenRead(kv.Value);
                    await input.CopyToAsync(output);
                }
            }
            CleanupSegmentedParts(temp);

            if (!File.Exists(temp) || new FileInfo(temp).Length != size) { TryDeleteFile(temp); return false; }
            if (!string.IsNullOrWhiteSpace(sha1) && await Sha1Async(temp) != sha1!.ToLowerInvariant()) { TryDeleteFile(temp); return false; }
            File.Move(temp, dest, true);
            return true;
        }
        catch
        {
            CleanupSegmentedParts(temp);
            return false;
        }
    }

    private readonly record struct Segment(long From, long To);

    private async Task DownloadRangeAsync(string url, long from, long to, string partPath, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(from, to);
        using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode != HttpStatusCode.PartialContent)
            throw new IOException("服务器没有返回分段（状态码 " + (int)resp.StatusCode + "）");

        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true);
        var buffer = new byte[64 * 1024];
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long total = 0;
        while (true)
        {
            readCts.CancelAfter(TimeSpan.FromSeconds(30));
            int read;
            try { read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("分段读取超时");
            }
            if (read == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            total += read;
        }

        long expected = to - from + 1;
        if (total != expected) throw new IOException($"分段长度不符：{total} != {expected}");
    }

    private async Task DownloadSequentialAsync(string url, string dest, string temp, string? sha1, long? expectedSize, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                long already = File.Exists(temp) ? new FileInfo(temp).Length : 0;
                if (expectedSize.HasValue && already >= expectedSize.Value) already = 0;

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (already > 0) req.Headers.Range = new RangeHeaderValue(already, null);
                using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                bool append = already > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                if (already > 0 && !append) already = 0;

                await using var input = await resp.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(temp, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true);
                var buffer = new byte[64 * 1024];
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    readCts.CancelAfter(TimeSpan.FromSeconds(30));
                    int read;
                    try { read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException("读取超时");
                    }
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                var info = new FileInfo(temp);
                if (expectedSize.HasValue && info.Length != expectedSize.Value)
                    throw new InvalidDataException("文件大小校验失败：" + Path.GetFileName(dest));
                if (!string.IsNullOrWhiteSpace(sha1) && await Sha1Async(temp) != sha1!.ToLowerInvariant())
                    throw new InvalidDataException("SHA-1 校验失败：" + Path.GetFileName(dest));

                File.Move(temp, dest, true);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                if (ex is InvalidDataException) TryDeleteFile(temp);
                if (attempt < 3 && !ct.IsCancellationRequested) await Task.Delay(400 * attempt, CancellationToken.None);
            }
        }
        throw new IOException("下载失败：" + Path.GetFileName(dest), last);
    }

    /// <summary>BMCLAPI 失败后用 MirrorZ（教育网镜像）再试一轮，60 秒预算。</summary>
    private async Task<bool> TryMirrorZAsync(string bmclapiUrl, string dest, string temp, string? sha1, long? expectedSize)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        foreach (string mirror in DlSources.MirrorZUrls(bmclapiUrl))
        {
            if (budget.IsCancellationRequested) break;
            try
            {
                await DownloadFromSourceAsync(mirror, dest, temp, sha1, expectedSize, budget.Token);
                Log("MirrorZ 镜像成功：" + ShortHost(mirror));
                return true;
            }
            catch
            {
                if (budget.IsCancellationRequested) break;
            }
        }
        return false;
    }

    private static void CleanupSegmentedParts(string temp)
    {
        try
        {
            string dir = Path.GetDirectoryName(temp)!;
            string pattern = Path.GetFileName(temp) + ".seg*";
            foreach (var file in Directory.EnumerateFiles(dir, pattern)) TryDeleteFile(file);
        }
        catch { }
    }
}
