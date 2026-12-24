using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MC_Launcher_Revival;

public partial class MainWindow : Window
{
    private const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private static HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    // Java 下载使用独立连接池，避免与游戏资源下载互相争抢连接。
    private static HttpClient JavaHttp = CreateJavaHttp();
    static MainWindow()
    {
        // 加一个明确的 UA：部分镜像/下载站会拒绝没有 UA 的请求（GitHub 也会）。
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
        JavaHttp.DefaultRequestHeaders.UserAgent.ParseAdd("XLauncher/5.0");
    }
    // 按 CPU 核数自适应：老机器少开一点，避免下载 + SHA-1 把机器压死；新机器最多 8 路。
    private static readonly int MaxParallel = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    private static readonly SemaphoreSlim DownloadSlots = new(MaxParallel, MaxParallel);
    // 资源包/模组这类小文件多、单个体积小，单独给更高的并发，避免被大文件堵住。
    private static readonly SemaphoreSlim AssetSlots = new(Math.Clamp(Environment.ProcessorCount, 6, 16), Math.Clamp(Environment.ProcessorCount, 6, 16));
    private static readonly long TotalRamBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    private List<VersionRow> _versions = new();
    private static readonly int[] MemoryOptions = { 1024, 2048, 4096, 6144, 8192, 12288, 16384 };
    private bool _autoCheckInstalled = true;
    private bool _skipSounds;   // 精简安装：跳过 assets 里的音效（省流量）
    private string _gameDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
    private string? _accessToken, _uuid, _username, _userType;
    private string? _refreshToken;
    private bool _offlineMode;
    private string? _javaPath;
    private Dictionary<string, string> _versionJavaPaths = new(StringComparer.OrdinalIgnoreCase);
    // 版本隔离：勾上的版本用自己的 versions/<id>/ 当游戏目录（存档、模组、配置各自独立）。
    private readonly HashSet<string> _isolatedVersions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>每个实例自己的内存、Java、备注（没设就用全局的）。</summary>
    private sealed class InstanceProfile
    {
        public int? Memory { get; set; }
        public string? JavaPath { get; set; }
        public string? Note { get; set; }
    }
    private Dictionary<string, InstanceProfile> _instances = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();
        StartUiPump();
        GameDirectoryText.Text = _gameDir;
        // 只在这里订阅一次；以前写在 LoadVersionsAsync 里，每刷新一次清单就多挂一个回调。
        VersionsList.SelectionChanged += (_, __) => { UpdateLaunchAvailability(); SyncIsolationCheck(); };
        IsolatedCheck.Checked += (_, __) => SetIsolation(true);
        IsolatedCheck.Unchecked += (_, __) => SetIsolation(false);
        SyncIsolationCheck();
        Log("X 启动器初始化：独立下载页、启动页、设置页与模组管理。");
        LoadSavedSettings();
        LoadNetworkSettings();
        if (!File.Exists(SettingsPath)) ApplyRecommendedMemory();
        // Java 自动安装开关改动后立即存盘，下次打开还是上次的选择。
        AutoJavaCheck.Checked += (_, __) => { try { SaveSettings(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); } };
        AutoJavaCheck.Unchecked += (_, __) => { try { SaveSettings(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); } };
        CheckInstalledVersions();
        ScanLocalVersions();
        _ = RestoreAccountAsync();
        Log($"性能适配：{Environment.ProcessorCount} 核 CPU，物理内存约 {Math.Max(1, TotalRamBytes / 1024 / 1024 / 1024)} GB，下载并发 {MaxParallel}，本次分配 {GetMemory()} MB。");
        Log("启动器已初始化。请先选择账户，再安装并启动游戏。");
    }

    // 日志与状态先入队，由定时器合并刷新：老机器上频繁同步 Invoke 会让下载线程排队等 UI。
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _pendingLog = new();
    private string? _pendingStatus;
    private int _logLines;

    private void Log(string text)
    {
        App.WriteLogLine(text);
        string line = $"[{DateTime.Now:HH:mm:ss}] {text}";
        _pendingLog.Enqueue(line);
        lock (_recentLogsLock)
        {
            _recentLogs.Add(line);
            if (_recentLogs.Count > 200) _recentLogs.RemoveAt(0);
        }
    }

    private void StartUiPump()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        timer.Tick += (_, __) => FlushUi();
        timer.Start();
    }

    private void FlushUi()
    {
        var sb = new System.Text.StringBuilder();
        while (sb.Length < 6000 && _pendingLog.TryDequeue(out var line)) sb.Append(line).Append(Environment.NewLine);
        if (sb.Length > 0)
        {
            string chunk = sb.ToString();
            LogText.AppendText(chunk);
            _logLines += chunk.Count(c => c == '\n');
            // 日志框无限增长会让老机器越来越卡：超过 1200 行就只留最后 600 行。
            if (_logLines > 1200)
            {
                var lines = LogText.Text.Split('\n');
                var tail = lines.Skip(Math.Max(0, lines.Length - 600)).ToArray();
                LogText.Text = string.Join("\n", tail);
                _logLines = tail.Length;
            }
            LogText.ScrollToEnd();
        }
        if (_pendingStatus is string status && !string.Equals(StatusText.Text, status, StringComparison.Ordinal))
            StatusText.Text = status;
    }

    private async void LoadVersions_Click(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

    private async Task LoadVersionsAsync()
    {
        SetStatus("正在连接 Mojang 官方版本清单……");
        try
        {
            var manifestBytes = await FetchBytesAsync(ManifestUrl);
            using var doc = JsonDocument.Parse(manifestBytes);
            var fresh = doc.RootElement.GetProperty("versions").EnumerateArray().Select(x => new VersionRow(
                x.GetProperty("id").GetString() ?? "",
                x.GetProperty("type").GetString() ?? "",
                (x.GetProperty("releaseTime").GetString() ?? "").Replace("T", " ").Replace("Z", ""),
                x.GetProperty("url").GetString() ?? "")).ToList();
            // 刷新官方清单时保留本地已安装版本（加载器版本、旧快照不在清单里），排在最前面。
            var local = LocalInstalledRows();
            var freshIds = new HashSet<string>(fresh.Select(v => v.Id), StringComparer.OrdinalIgnoreCase);
            fresh.InsertRange(0, local.Where(v => !freshIds.Contains(v.Id)));
            string selectedId = SelectedVersionId();
            _versions = fresh;
            VersionsList.ItemsSource = null;
            VersionsList.ItemsSource = _versions;
            if (!string.IsNullOrWhiteSpace(selectedId))
                VersionsList.SelectedItem = _versions.FirstOrDefault(v => string.Equals(v.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            SetStatus($"成功获取 {fresh.Count} 个版本（本地已安装 {local.Count} 个已合并）。");
            Log($"版本清单已加载：{_versions.Count} 个版本。");
        }
        catch (Exception ex) { SetStatus("获取版本列表失败：" + ex.Message); Log("清单失败：" + ex); }
    }

    /// <summary>本地 versions/ 里真正装好的版本（有版本 JSON 且继承链根的 jar 存在）。</summary>
    private List<VersionRow> LocalInstalledRows()
    {
        var rows = new List<VersionRow>();
        try
        {
            string versionsDir = Path.Combine(_gameDir, "versions");
            if (!Directory.Exists(versionsDir)) return rows;
            foreach (string dir in Directory.GetDirectories(versionsDir))
            {
                string id = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!VersionLooksInstalled(id)) continue;
                string json = Path.Combine(dir, id + ".json");
                rows.Add(new VersionRow(id, "local", File.GetLastWriteTime(json).ToString("yyyy-MM-dd HH:mm:ss"), ""));
            }
        }
        catch (Exception ex) { Log("扫描本地版本失败：" + ex.Message); }
        return rows;
    }

    /// <summary>启动时扫描本地已安装版本：不联网也能在列表里选到并启动。</summary>
    private void ScanLocalVersions()
    {
        var rows = LocalInstalledRows();
        bool added = false;
        foreach (var row in rows)
        {
            if (_versions.Any(v => string.Equals(v.Id, row.Id, StringComparison.OrdinalIgnoreCase))) continue;
            _versions.Insert(0, row);
            added = true;
        }
        if (!added) return;
        VersionsList.ItemsSource = null;
        VersionsList.ItemsSource = _versions;
        if (VersionsList.SelectedItem == null) VersionsList.SelectedItem = _versions.FirstOrDefault();
        Log($"本地扫描到 {rows.Count} 个已安装版本：" + string.Join("、", rows.Take(8).Select(v => v.Id)));
    }

    private void SetStatus(string text) => _pendingStatus = "状态：" + text;

    private void DetectJava_Click(object sender, RoutedEventArgs e)
    {
        foreach (var path in new[] {
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JAVA_HOME")) ? "" :
                Path.Combine(Environment.GetEnvironmentVariable("JAVA_HOME")!, "bin", "java.exe"),
            "java.exe"
        }.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            try
            {
                var psi = new ProcessStartInfo(path, "-version") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                if (p == null) continue;
                var output = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                SetStatus("Java 检测结果：" + output.Trim());
                Log("Java 检测：" + output.Trim());
                return;
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
        SetStatus("未找到 Java。请安装适配 Minecraft 版本的 Java，并配置 PATH 或 JAVA_HOME。");
    }
}
