using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MC_Launcher_Revival;

public partial class MainWindow
{

    /// <summary>检查 GitHub 上有没有比当前更新的 release。</summary>
    /// <summary>开始一次下载会话：重置统计并弹出进度窗口。</summary>
    private void BeginDownloadSession(string stage)
    {
        _dlCts?.Dispose();
        _dlCts = new CancellationTokenSource();
        _dlTotalFiles = 0; _dlDoneFiles = 0; _dlBytes = 0; _dlTotalBytes = 0;
        _dlStarted = DateTime.Now; _dlStage = stage;
        if (_dlCancelBtn != null) _dlCancelBtn.IsEnabled = true;
        if (InstallSelectedButton != null) InstallSelectedButton.IsEnabled = false;
        ShowDownloadWindow();
    }

    private void ShowDownloadWindow()
    {
        if (_dlWindow is { IsVisible: true }) return;
        _dlWindow = new Window
        {
            Title = "下载进度", Width = 540, Height = 300, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White, ResizeMode = ResizeMode.NoResize
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        _dlStageText = new TextBlock { Text = _dlStage, FontSize = 16, FontWeight = FontWeights.SemiBold };
        _dlBar = new ProgressBar { Height = 14, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 14, 0, 12) };
        _dlPct = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold };
        _dlCount = new TextBlock { Margin = new Thickness(0, 6, 0, 0), Foreground = Brushes.DimGray };
        _dlSpeed = new TextBlock { Margin = new Thickness(0, 4, 0, 0), Foreground = Brushes.DimGray };
        _dlCancelBtn = new Button
        {
            Content = "取消下载", HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(16, 6, 16, 6)
        };
        _dlCancelBtn.Click += (_, __) => CancelDownloadSession();
        panel.Children.Add(_dlStageText);
        panel.Children.Add(_dlBar);
        panel.Children.Add(_dlPct);
        panel.Children.Add(_dlCount);
        panel.Children.Add(_dlSpeed);
        panel.Children.Add(_dlCancelBtn);
        _dlWindow.Content = panel;

        _dlTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(400) };
        _dlTimer.Tick += (_, __) => UpdateDownloadWindow();
        _dlTimer.Start();
        _dlWindow.Closed += (_, __) => { _dlTimer?.Stop(); _dlTimer = null; _dlWindow = null; };
        _dlWindow.Show();
    }

    private void UpdateDownloadWindow()
    {
        if (_dlWindow == null) return;
        double bytesPct = _dlTotalBytes > 0 ? Math.Min(100, _dlBytes * 100.0 / _dlTotalBytes) : 0;
        double filePct = _dlTotalFiles > 0 ? Math.Min(100, _dlDoneFiles * 100.0 / _dlTotalFiles) : 0;
        bool finished = _dlTotalFiles > 0 && _dlDoneFiles >= _dlTotalFiles;
        double pct = _dlTotalBytes > 0 ? Math.Max(bytesPct, filePct) : filePct;
        if (!finished && pct >= 100) pct = 99.0;
        if (_dlBar != null) _dlBar.Value = pct;
        if (_dlPct != null) _dlPct.Text = $"{pct:F1}%";
        if (_dlCount != null)
            _dlCount.Text = $"已完成 {_dlDoneFiles} / {_dlTotalFiles} 个文件 · 还剩 {Math.Max(0, _dlTotalFiles - _dlDoneFiles)} 个";
        if (_dlSpeed != null)
        {
            double sec = Math.Max(1, (DateTime.Now - _dlStarted).TotalSeconds);
            _dlSpeed.Text = $"已下载 {_dlBytes / 1024d / 1024d:F1} MB · 用时 {sec:F0}s · 约 {_dlBytes / 1024d / 1024d / sec:F2} MB/s";
        }
        if (_dlStageText != null) _dlStageText.Text = _dlStage;
    }

    /// <summary>进度窗口里的「取消下载」：通知所有正在进行的下载停止。</summary>
    private void CancelDownloadSession()
    {
        if (_dlCts == null || _dlCts.IsCancellationRequested) return;
        try { _dlCts.Cancel(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        if (_dlCancelBtn != null) _dlCancelBtn.IsEnabled = false;
        _dlStage = "正在取消……";
        Log("用户点了取消，正在停止下载。");
        UpdateDownloadWindow();
    }

    /// <summary>结束下载会话：把结果写在窗口上，3 秒后自动关闭。</summary>
    private void EndDownloadSession(string message, bool ok = true)
    {
        _dlTimer?.Stop();
        _dlCts = null;   // 会话结束：之后的下载（开服/更新等）不再沿用这次可能已取消的令牌
        if (_dlCancelBtn != null) _dlCancelBtn.IsEnabled = false;
        if (InstallSelectedButton != null) InstallSelectedButton.IsEnabled = true;
        _dlStage = message;
        UpdateDownloadWindow();
        if (_dlBar != null) _dlBar.Value = ok ? 100 : _dlBar.Value;
        var win = _dlWindow;
        if (win != null)
        {
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            t.Tick += (_, __) => { t.Stop(); try { win.Close(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); } };
            t.Start();
        }
    }

    private void RemotePanel_Click(object sender, RoutedEventArgs e) => StartRemotePanel();

    private System.Net.Sockets.TcpListener? _remoteListener;
    private string? _remoteToken;   // 手机遥控的一次性口令：/api/status 与 /api/launch 都要带它
    private readonly List<string> _recentLogs = new();
    private readonly object _recentLogsLock = new();
    private static readonly SemaphoreSlim RemoteConnections = new(8, 8);
    private readonly Dictionary<string, (DateTime Start, int Count)> _remoteRate = new();
    private readonly object _remoteRateLock = new();

    // 下载进度统计（给进度窗口用）
    private int _dlTotalFiles, _dlDoneFiles;
    private long _dlBytes, _dlTotalBytes;
    private DateTime _dlStarted = DateTime.Now;
    private string _dlStage = "";
    private Window? _dlWindow;
    private ProgressBar? _dlBar;
    private TextBlock? _dlPct, _dlCount, _dlSpeed, _dlStageText;
    private System.Windows.Threading.DispatcherTimer? _dlTimer;
    private Button? _dlCancelBtn;
    private CancellationTokenSource? _dlCts;   // 当前下载会话的取消源（EndDownloadSession 后清空）
    private bool _installBusy;
    /// <summary>当前下载会话的令牌；不在会话里（开服/更新/曼德林等）就是 None。</summary>
    private CancellationToken DownloadToken => _dlCts?.Token ?? CancellationToken.None;

    /// <summary>手机遥控面板：电脑上开一个小网页，手机浏览器能看状态、启动游戏、看日志。</summary>
    private void StartRemotePanel()
    {
        if (_remoteListener != null) { MessageBox.Show("面板已经在运行：http://" + LocalIPv4() + ":51234/?token=" + _remoteToken); return; }
        try
        {
            _remoteToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _remoteListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 51234);
            _remoteListener.Start();
            _ = Task.Run(ServeRemoteAsync);
            string ip = LocalIPv4();
            Log("手机遥控面板已启动：http://" + ip + ":51234（访问需要本次口令）");
            MessageBox.Show("手机和电脑连同一个 WiFi，用手机浏览器打开：\n\nhttp://" + ip + ":51234/?token=" + _remoteToken +
                "\n\n链接里的 token 是这次随机的口令，别人没有就打不开。", "手机遥控面板");
        }
        catch (Exception ex)
        {
            Log("遥控面板启动失败：" + ex.Message);
            MessageBox.Show("启动失败：" + ex.Message);
        }
    }

    /// <summary>关闭手机遥控服务：网页上的「关闭遥控」按钮或电脑端调用。</summary>
    private void StopRemotePanel()
    {
        try { _remoteListener?.Stop(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        _remoteListener = null;
        _remoteToken = null;
        Log("手机遥控面板已关闭（要再开就点首页的“手机遥控”）。");
    }

    private static string LocalIPv4()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return addr.Address.ToString();
            }
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        return "127.0.0.1";
    }

    private async Task ServeRemoteAsync()
    {
        var listener = _remoteListener;
        if (listener == null) return;
        while (true)
        {
            System.Net.Sockets.TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); return; }
            // 同时处理的连接最多 8 个，多了直接关掉，避免被刷爆线程/内存。
            if (!RemoteConnections.Wait(0)) { try { client.Dispose(); } catch (Exception __ex2) { ErrorLog.Swallowed(__ex2); } continue; }
            _ = Task.Run(async () =>
            {
                try
                {
                    using var stream = client.GetStream();
                    // 默认只允许本机 / 局域网访问（含 Tailscale 这类 100.64/10 地址）。
                    string remoteKey = "unknown";
                    if (client.Client.RemoteEndPoint is System.Net.IPEndPoint rep)
                    {
                        if (!IsLanAddress(rep.Address)) return;
                        remoteKey = rep.Address.ToString();
                    }
                    if (!AllowRemoteRequest(remoteKey)) return;

                    string? head = await ReadHttpHeadAsync(stream);
                    if (head == null) return;
                    string[] lines = head.Split("\r\n");
                    string[] parts = lines[0].Split(' ');
                    string method = parts.Length > 0 ? parts[0] : "";
                    string rawPath = parts.Length > 1 ? parts[1] : "/";
                    int qm = rawPath.IndexOf('?');
                    string path = qm >= 0 ? rawPath[..qm] : rawPath;
                    string query = qm >= 0 ? rawPath[(qm + 1)..] : "";

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string line in lines.Skip(1))
                    {
                        int ci = line.IndexOf(':');
                        if (ci > 0) headers[line[..ci].Trim()] = line[(ci + 1)..].Trim();
                    }
                    // 跨站请求校验：带了 Origin 就必须是 http://<局域网地址>:51234。
                    if (headers.TryGetValue("Origin", out var originHeader) && originHeader.Length > 0
                        && !IsRemoteOriginAllowed(originHeader))
                    {
                        byte[] bad = System.Text.Encoding.UTF8.GetBytes("{\"error\":\"来源不允许\"}");
                        byte[] badHead = System.Text.Encoding.ASCII.GetBytes(
                            "HTTP/1.1 403 Forbidden\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + bad.Length + "\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(badHead);
                        await stream.WriteAsync(bad);
                        return;
                    }
                    string queryToken = QueryValue(query, "token");
                    string cookieToken = "";
                    if (headers.TryGetValue("Cookie", out var cookieHeader))
                        foreach (string part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            if (part.StartsWith("XL_TOKEN=", StringComparison.Ordinal)) { cookieToken = part["XL_TOKEN=".Length..]; break; }

                    bool hasQueryToken = RemoteTokenMatches(queryToken);

                    // 带 ?token=… 打开首页：换成 HttpOnly Cookie 后跳到不带口令的地址，
                    // 地址栏 / 历史记录里就不会一直挂着口令。
                    if (path == "/" && hasQueryToken)
                    {
                        string redirect =
                            "HTTP/1.1 303 See Other\r\nLocation: /\r\nSet-Cookie: XL_TOKEN=" + _remoteToken +
                            "; Path=/; HttpOnly; SameSite=Strict\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(redirect));
                        return;
                    }

                    if (!RemoteTokenMatches(cookieToken) && !hasQueryToken)
                    {
                        byte[] deny = System.Text.Encoding.UTF8.GetBytes("{\"error\":\"需要口令\"}");
                        byte[] denyHead = System.Text.Encoding.ASCII.GetBytes(
                            "HTTP/1.1 403 Forbidden\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + deny.Length + "\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(denyHead);
                        await stream.WriteAsync(deny);
                        return;
                    }

                    string body; string contentType = "text/html; charset=utf-8";
                    int status = 200;
                    if (path.StartsWith("/api/status")) { contentType = "application/json; charset=utf-8"; body = BuildStatusJson(); }
                    else if (path.StartsWith("/api/launch") && method == "POST")
                    {
                        contentType = "application/json; charset=utf-8";
                        if (QueryValue(query, "confirm") != "1") { status = 400; body = "{\"error\":\"需要 confirm=1\"}"; }
                        else if (!TryEnterRemoteLaunchCooldown())
                        {
                            status = 429;
                            body = "{\"error\":\"点得太频繁了，等几秒再试\"}";
                        }
                        else
                        {
                            string id = QueryValue(query, "id");
                            _ = Dispatcher.BeginInvoke(() => LaunchFromRemote(id));
                            body = "{\"ok\":true}";
                        }
                    }
                    else if (path.StartsWith("/api/stop") && method == "POST")
                    {
                        contentType = "application/json; charset=utf-8";
                        body = "{\"ok\":true}";
                        _ = Dispatcher.BeginInvoke(() => StopRemotePanel());
                    }
                    else if (path.StartsWith("/api/launch") || path.StartsWith("/api/stop"))
                    {
                        contentType = "application/json; charset=utf-8";
                        status = 405;
                        body = "{\"error\":\"请用 POST\"}";
                    }
                    else body = RemotePanelHtml();

                    byte[] payload = System.Text.Encoding.UTF8.GetBytes(body);
                    string statusLine = status == 200 ? "200 OK" : status == 405 ? "405 Method Not Allowed" : status == 429 ? "429 Too Many Requests" : "400 Bad Request";
                    string headText = "HTTP/1.1 " + statusLine +
                        "\r\nContent-Type: " + contentType + "\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(headText));
                    await stream.WriteAsync(payload);
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                finally { try { client.Dispose(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); } RemoteConnections.Release(); }
            });
        }
    }

    /// <summary>手写请求头读取：最多 8 KB、10 秒超时，避免慢连接拖住或一个请求灌爆内存。</summary>
    private static async Task<string?> ReadHttpHeadAsync(System.Net.Sockets.NetworkStream stream, int maxBytes = 8192, int timeoutSeconds = 10)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        byte[] buffer = new byte[maxBytes];
        int total = 0;
        while (total < maxBytes)
        {
            int n;
            try { n = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), cts.Token); }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); return null; }
            if (n <= 0) return null;
            total += n;
            for (int i = 4; i <= total; i++)
            {
                if (buffer[i - 4] == '\r' && buffer[i - 3] == '\n' && buffer[i - 2] == '\r' && buffer[i - 1] == '\n')
                    return System.Text.Encoding.ASCII.GetString(buffer, 0, i - 4);
            }
        }
        return null;
    }

    private static string QueryValue(string query, string key)
    {
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (!string.Equals(pair[..eq], key, StringComparison.Ordinal)) continue;
            return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return "";
    }

    /// <summary>只把本机 / 局域网（含 Tailscale 这类 100.64.0.0/10）当成允许访问的来源。</summary>
    private static bool IsLanAddress(System.Net.IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(address)) return true;
        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            return false;
        }
        return (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);
    }

    /// <summary>每个来源 IP 统一限流：10 秒内最多 60 个请求。</summary>
    private bool AllowRemoteRequest(string key)
    {
        lock (_remoteRateLock)
        {
            DateTime now = DateTime.UtcNow;
            if (!_remoteRate.TryGetValue(key, out var e) || (now - e.Start).TotalSeconds > 10)
            {
                if (_remoteRate.Count > 64) _remoteRate.Clear();
                _remoteRate[key] = (now, 1);
                return true;
            }
            if (e.Count >= 60) return false;
            _remoteRate[key] = (e.Start, e.Count + 1);
            return true;
        }
    }

    /// <summary>跨站请求校验：Origin 必须是 http://本机/局域网地址:51234。</summary>
    private static bool IsRemoteOriginAllowed(string origin)
    {
        try
        {
            var uri = new Uri(origin);
            if (uri.Scheme != Uri.UriSchemeHttp || uri.Port != 51234) return false;
            if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
            return System.Net.IPAddress.TryParse(uri.Host, out var ip) && IsLanAddress(ip);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; }
    }

    private readonly object _remoteLaunchLock = new();
    private DateTime _lastRemoteLaunch = DateTime.MinValue;
    private bool TryEnterRemoteLaunchCooldown()
    {
        lock (_remoteLaunchLock)
        {
            if ((DateTime.UtcNow - _lastRemoteLaunch).TotalSeconds < 3) return false;
            _lastRemoteLaunch = DateTime.UtcNow;
            return true;
        }
    }

    private void LaunchFromRemote(string id)
    {
        try
        {
            var row = _versions.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
            if (row == null) { Log("遥控：没有这个版本 " + id); return; }
            VersionsList.SelectedItem = row;
            Launch_Click(this, new RoutedEventArgs());
        }
        catch (Exception ex) { Log("遥控启动失败：" + ex.Message); }
    }

    private string BuildStatusJson()
    {
        string[] logs;
        lock (_recentLogsLock) logs = _recentLogs.TakeLast(40).ToArray();
        return JsonSerializer.Serialize(new
        {
            version = SelectedVersionId(),
            versions = _versions.Select(v => v.Id).Take(50).ToArray(),
            logs
        });
    }

    /// <summary>口令比较用固定时间比较，别让耗时泄漏匹配了多少字符。</summary>
    private bool RemoteTokenMatches(string? token)
    {
        if (string.IsNullOrEmpty(_remoteToken) || string.IsNullOrEmpty(token)) return false;
        byte[] a = System.Text.Encoding.UTF8.GetBytes(token);
        byte[] b = System.Text.Encoding.UTF8.GetBytes(_remoteToken);
        return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    private string RemotePanelHtml() => "<!doctype html><html lang=\"zh\"><head><meta charset=\"utf-8\">"
        + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>X 启动器 · 手机遥控</title>"
        + "<style>body{font-family:system-ui,sans-serif;background:#f5f6f8;margin:0;padding:16px;color:#1f2430}"
        + "h1{font-size:18px;margin:0 0 12px}.card{background:#fff;border:1px solid #e9ecf2;border-radius:12px;padding:14px;margin-bottom:12px}"
        + "select,button{font-size:15px;padding:10px;border-radius:8px;border:1px solid #dde3ec;width:100%}"
        + "button{background:#3a6fe0;color:#fff;border:0;margin-top:10px}"
        + "pre{font-size:12px;background:#fbfcfe;padding:10px;border-radius:8px;overflow:auto;max-height:45vh;white-space:pre-wrap}</style></head><body>"
        + "<h1>X 启动器 · 手机遥控</h1><div class=\"card\"><select id=\"v\"></select><button onclick=\"launch()\">启动游戏</button></div>"
        + "<div class=\"card\"><button onclick=\"shutdown()\" style=\"background:#b23b3b\">关闭遥控</button></div>"
        + "<div class=\"card\"><pre id=\"log\">加载中…</pre></div><script>"
        + "async function refresh(){const r=await fetch('/api/status');const d=await r.json();const sel=document.getElementById('v');"
        + "if(!sel.dataset.done){sel.innerHTML=d.versions.map(x=>'<option'+(x===d.version?' selected':'')+'>'+x+'</option>').join('');sel.dataset.done=1;}"
        + "document.getElementById('log').textContent=(d.logs||[]).join('\n')||'（暂无日志）';}"
        + "function launch(){const id=document.getElementById('v').value;if(!confirm('确定现在启动游戏 '+id+' 吗？'))return;fetch('/api/launch?confirm=1&id='+encodeURIComponent(id),{method:'POST'}).then(()=>setTimeout(refresh,1500));}"
        + "function shutdown(){if(!confirm('关闭手机遥控服务？关闭后这个页面就打不开了。'))return;fetch('/api/stop',{method:'POST'}).then(()=>{alert('已关闭，电脑上的遥控面板已停。');});}"
        + "refresh();setInterval(refresh,3000);</script></body></html>";
}
