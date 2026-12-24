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


    private async void InstallJava_Click(object sender, RoutedEventArgs e)
    {
        int major = JavaVersionCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out int v) ? v : 21;
        if (MessageBox.Show($"将从 Eclipse Adoptium 官方 API 下载 Temurin Java {major}（Windows x64）。是否继续？", $"自动安装 Java {major}", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await InstallJavaRuntimeAsync(major); }
        catch (Exception ex) { SetStatus("Java 自动安装失败：" + ex.Message); Log("Java 安装错误：" + ex); MessageBox.Show(ex.Message, "Java 安装失败"); }
    }

    /// <summary>在清华 Adoptium 镜像里找对应主版本的 Windows x64 zip；找不到返回 null。</summary>
    private static async Task<string?> FindTunaJavaUrlAsync(int major)
    {
        foreach (string kind in new[] { "jre", "jdk" })
        {
            try
            {
                string dir = $"https://mirrors.tuna.tsinghua.edu.cn/Adoptium/{major}/{kind}/x64/windows/";
                using var resp = await Http.GetAsync(dir);
                if (!resp.IsSuccessStatusCode) continue;
                string html = await resp.Content.ReadAsStringAsync();
                var matches = System.Text.RegularExpressions.Regex.Matches(html, @"href=""([^""]+\.zip)""");
                if (matches.Count == 0) continue;
                string file = matches[matches.Count - 1].Groups[1].Value;
                return dir + file;
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
        return null;
    }

    /// <summary>探测 Adoptium 是否提供该包；网络异常时返回 true，交给正式下载流程去重试和报错。</summary>
    private async Task<bool> AdoptiumHasPackageAsync(string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return true; }
    }

    // 同一时间只允许一个 Java 安装流程，避免两次点击抢同一个 .zip.part。
    private static readonly SemaphoreSlim JavaInstallGate = new(1, 1);

    /// <summary>删文件；被占用时只记日志，不往上抛（典型场景：杀毒软件或另一条下载线程还开着句柄）。</summary>
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            try { System.Diagnostics.Debug.WriteLine($"删除失败 {path}: {ex.Message}"); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    private async Task<string> InstallJavaRuntimeAsync(int major)
    {
        // 不排队也不硬闯：已有安装在进行时直接给一句明确提示，比让用户干等或报文件占用好。
        if (!await JavaInstallGate.WaitAsync(0))
            throw new InvalidOperationException("Java 正在安装中（可能是上一次点击触发的），请等这一次完成后再试。");
        try { return await InstallJavaRuntimeCoreAsync(major); }
        finally { JavaInstallGate.Release(); }
    }

    private async Task<string> InstallJavaRuntimeCoreAsync(int major)
    {
        if (major < 8 || major > 99) throw new ArgumentOutOfRangeException(nameof(major));
        string javaRoot = Path.Combine(_gameDir, "runtime");
        string installDir = Path.Combine(javaRoot, $"temurin-{major}");
        Directory.CreateDirectory(javaRoot);
        string? existing = Directory.Exists(installDir) ? Directory.GetFiles(installDir, "java.exe", SearchOption.AllDirectories).FirstOrDefault(x => x.Replace('\\','/').Contains("/bin/java.exe", StringComparison.OrdinalIgnoreCase)) : null;
        if (existing != null && IsJavaCompatible(existing, major)) { _javaPath = existing; return existing; }
        SetStatus($"正在查询 Adoptium 官方 Java {major} 下载包……");
        Log($"开始下载 Eclipse Temurin Java {major}。安装目录：{installDir}");
        // 国内网络直连 Adoptium 会 302 到 GitHub，经常超时；优先用清华镜像，失败再回退官方。
        string? api = await FindTunaJavaUrlAsync(major);
        if (api != null)
        {
            Log($"Java {major} 使用清华镜像下载：{api}");
        }
        else
        {
            api = $"https://api.adoptium.net/v3/binary/latest/{major}/ga/windows/x64/jre/hotspot/normal/eclipse";
            if (!await AdoptiumHasPackageAsync(api))
            {
                api = $"https://api.adoptium.net/v3/binary/latest/{major}/ga/windows/x64/jdk/hotspot/normal/eclipse";
                Log($"Adoptium 没有 Java {major} 的 JRE 包，改用 JDK 包。");
            }
            Log($"清华镜像不可用，回退 Adoptium 官方源：{api}");
        }
        string archive = Path.Combine(javaRoot, $"temurin-{major}.zip");
        await DownloadJavaArchiveAsync(api, archive, major);
        if (!File.Exists(archive) || new FileInfo(archive).Length < 1024 * 1024) throw new InvalidDataException("Java 下载包大小异常，已拒绝解压。");
        SetStatus($"Java {major} 下载完成，正在解压……");
        if (Directory.Exists(installDir)) Directory.Delete(installDir, true);
        Directory.CreateDirectory(installDir);
        ExtractZipSafe(archive, installDir);
        TryDeleteFile(archive);
        string? javaExe = Directory.GetFiles(installDir, "java.exe", SearchOption.AllDirectories).FirstOrDefault(x => x.Replace('\\','/').Contains("/bin/java.exe", StringComparison.OrdinalIgnoreCase));
        if (javaExe == null) throw new FileNotFoundException("压缩包中没有找到 bin/java.exe。");
        if (!TryGetJavaMajor(javaExe, out int installedMajor) || installedMajor != major)
        {
            try { Directory.Delete(installDir, true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            throw new InvalidDataException($"Java 安装校验失败：期望 Java {major}，实际检测到 {installedMajor}。");
        }
        _javaPath = javaExe;
        SetStatus($"Java {major} 安装完成并通过版本校验：" + javaExe);
        Log($"Java {major} 安装完成：" + javaExe);
        return javaExe;
    }

    private async Task DownloadJavaArchiveAsync(string url, string archive, int major)
    {
        string partial = archive + ".part";
        var cancel = DownloadToken;
        cancel.ThrowIfCancellationRequested();
        Exception? lastError = null;
        const int maxAttempts = 5;
        const int bufferSize = 1024 * 1024; // 1 MiB 缓冲，减少小块 I/O 开销
        // 下载服务器支持 HTTP Range 时，尝试 4 路分段并发；不支持则自动回退到续传单流。
        bool allowParallel = !url.Contains("mirrors.tuna", StringComparison.OrdinalIgnoreCase);
        if (allowParallel && await TryDownloadJavaInParallelAsync(url, partial, major))
        {
            File.Move(partial, archive, true);
            Log($"Java {major} 多线程下载完成，文件大小：{new FileInfo(archive).Length / 1048576d:F1} MB。");
            return;
        }
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                long offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromMinutes(15));
                using var response = await JavaHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                // 只有服务器明确返回 206 才能追加；若忽略 Range 返回 200，就安全地从头覆盖。
                // HTTP 416 表示请求的 Range 超出服务器文件长度：旧 .part 不能继续追加。
                if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    long? serverTotal = TryReadRangeTotal(response);
                    // 本地 .part 已经等于服务器文件总长度，说明上次其实已经下完（例如写完文件但没来得及改名），直接复用。
                    if (serverTotal.HasValue && File.Exists(partial) && new FileInfo(partial).Length == serverTotal.Value && TryFinalizeArchive(partial, archive, major))
                        return;
                    TryDeleteFile(partial);
                    throw new IOException("服务器返回 HTTP 416，已删除无效续传文件；下一次将从头下载。");
                }
                bool append = offset > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
                // 注意：ContentRange 缺失时不能直接比较（null != offset 恒为 true，会误删一个完好的续传文件）。
                if (append && response.Content.Headers.ContentRange is { From: long rangeFrom } && rangeFrom != offset)
                {
                    TryDeleteFile(partial);
                    throw new IOException("服务器返回的续传起始位置与本地文件长度不一致，已重置下载。");
                }
                if (offset > 0 && !append) offset = 0;
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentRange?.Length;
                if (!totalBytes.HasValue && response.Content.Headers.ContentLength.HasValue)
                    totalBytes = response.Content.Headers.ContentLength.Value + offset;

                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using var output = new FileStream(partial,
                    append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                byte[] buffer = new byte[bufferSize];
                long received = offset;
                var clock = Stopwatch.StartNew();
                long lastReport = 0;
                while (true)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token);
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    received += read;
                    if (clock.ElapsedMilliseconds - lastReport >= 700)
                    {
                        double mbps = received / 1024d / 1024d / Math.Max(0.001, clock.Elapsed.TotalSeconds);
                        string sizeText = totalBytes.HasValue
                            ? $"{received / 1048576d:F1}/{totalBytes.Value / 1048576d:F1} MB"
                            : $"{received / 1048576d:F1} MB";
                        string percent = totalBytes.HasValue && totalBytes.Value > 0
                            ? $"（{Math.Min(100, received * 100d / totalBytes.Value):F0}%）" : "";
                        SetStatus($"正在下载 Java {major}：{sizeText}{percent}，速度 {mbps:F2} MB/s，第 {attempt}/{maxAttempts} 次");
                        lastReport = clock.ElapsedMilliseconds;
                    }
                }
                await output.FlushAsync(timeout.Token);
                if (totalBytes.HasValue && new FileInfo(partial).Length != totalBytes.Value)
                    throw new IOException($"下载长度不完整：已收到 {new FileInfo(partial).Length} 字节，预期 {totalBytes.Value} 字节。将尝试续传。");

                // 先完整打开 ZIP，避免损坏包进入安装目录。
                if (!TryFinalizeArchive(partial, archive, major)) throw new InvalidDataException("Java 下载包校验失败（压缩包为空或无法改名）。");
                return;
            }
            catch (Exception ex)
            {
                if (cancel.IsCancellationRequested) throw;   // 用户点了取消
                lastError = ex;
                Log($"Java {major} 下载第 {attempt} 次失败：{ex.Message}");
                if (attempt < maxAttempts)
                {
                    SetStatus($"Java {major} 下载中断，保留已下载数据，{attempt}/{maxAttempts} 次失败，准备续传……");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, attempt * 2)));
                }
            }
        }
        throw new IOException($"Java {major} 下载连续失败 {maxAttempts} 次。已保留临时下载文件（如果服务器支持 Range，下次可续传）。最后错误：{lastError?.Message}", lastError);
    }

    /// <summary>读取 416 响应里的文件总长度（形如 Content-Range: bytes */1234）。</summary>
    private static long? TryReadRangeTotal(HttpResponseMessage response)
    {
        var range = response.Content.Headers.ContentRange;
        if (range?.HasLength == true) return range.Length;
        if (!response.Content.Headers.TryGetValues("Content-Range", out var values)) return null;
        string? raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        int slash = raw.LastIndexOf('/');
        return slash > 0 && long.TryParse(raw[(slash + 1)..].Trim(), out long total) ? total : null;
    }

    /// <summary>校验下载完成的 ZIP 并将其改名为最终文件；失败返回 false，不抛异常。</summary>
    private bool TryFinalizeArchive(string partial, string archive, int major)
    {
        try
        {
            using (var zip = ZipFile.OpenRead(partial))
            {
                if (zip.Entries.Count == 0) return false;
            }
            File.Move(partial, archive, true);
            Log($"Java {major} 下载完成，文件大小：{new FileInfo(archive).Length / 1048576d:F1} MB。");
            return true;
        }
        catch (Exception ex)
        {
            Log($"Java {major} 下载包校验失败：{ex.Message}");
            return false;
        }
    }

    private async Task<bool> TryDownloadJavaInParallelAsync(string url, string partial, int major)
    {
        const int workerCount = 4;
        const int bufferSize = 1024 * 1024;
        var cancel = DownloadToken;
        long totalLength;
        // 不复用上一次崩溃留下的分段文件，避免把不同下载批次的数据拼在一起。
        for (int i = 0; i < workerCount; i++)
            try { string stale = partial + $".seg{i}"; if (File.Exists(stale)) File.Delete(stale); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        try
        {
            using var probeRequest = new HttpRequestMessage(HttpMethod.Get, url);
            probeRequest.Headers.Range = new RangeHeaderValue(0, 0);
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var probe = await JavaHttp.SendAsync(probeRequest, HttpCompletionOption.ResponseHeadersRead, probeTimeout.Token);
            if (probe.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                probe.Content.Headers.ContentRange?.Length is not long detectedLength || detectedLength < 2 * 1024 * 1024)
                return false;
            totalLength = detectedLength;
            // 丢弃探测响应的单字节内容，后续按明确的区间重新下载。
            await using var probeStream = await probe.Content.ReadAsStreamAsync(probeTimeout.Token);
            await probeStream.CopyToAsync(Stream.Null, 8192, probeTimeout.Token);
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) throw;
            Log($"Java {major} 服务器不支持分段探测，改用普通下载：{ex.Message}");
            return false;
        }

        long completed = 0;
        var clock = Stopwatch.StartNew();
        long segmentSize = (totalLength + workerCount - 1) / workerCount;
        string[] segmentPaths = Enumerable.Range(0, workerCount).Select(i => partial + $".seg{i}").ToArray();
        try
        {
            var tasks = Enumerable.Range(0, workerCount).Select(async index =>
            {
                long from = index * segmentSize;
                long to = Math.Min(totalLength - 1, from + segmentSize - 1);
                if (from > to) return;
                string segmentPath = segmentPaths[index];
                for (int attempt = 1; attempt <= 4; attempt++)
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.Range = new RangeHeaderValue(from, to);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        timeout.CancelAfter(TimeSpan.FromMinutes(15));
                        using var response = await JavaHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                            response.Content.Headers.ContentRange?.From != from ||
                            response.Content.Headers.ContentRange?.To != to)
                            throw new IOException("下载服务器未正确返回分段数据。");
                        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                        await using var output = new FileStream(segmentPath, FileMode.Create, FileAccess.Write, FileShare.None,
                            bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        byte[] buffer = new byte[bufferSize];
                        long segmentReceived = 0;
                        while (true)
                        {
                            int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token);
                            if (read == 0) break;
                            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                            segmentReceived += read;
                            long nowDone = Interlocked.Add(ref completed, read);
                            double speed = nowDone / 1048576d / Math.Max(0.001, clock.Elapsed.TotalSeconds);
                            SetStatus($"Java {major} 加速下载：{nowDone / 1048576d:F1}/{totalLength / 1048576d:F1} MB（{nowDone * 100d / totalLength:F0}%），{speed:F2} MB/s，4 路并发");
                        }
                        if (segmentReceived != to - from + 1)
                            throw new IOException($"分段 {index + 1} 长度不完整。");
                        return;
                    }
                    catch (Exception __ex) { ErrorLog.Swallowed(__ex);
                        TryDeleteFile(segmentPath);
                        if (cancel.IsCancellationRequested) throw;
                        if (attempt == 4) throw;
                        await Task.Delay(500 * attempt, cancel);
                    }
                }
            });
            await Task.WhenAll(tasks);
            await using var combined = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            foreach (string segment in segmentPaths)
            {
                if (!File.Exists(segment)) continue;
                cancel.ThrowIfCancellationRequested();
                await using var input = File.OpenRead(segment);
                await input.CopyToAsync(combined, bufferSize, cancel);
            }
            await combined.FlushAsync(cancel);
            if (new FileInfo(partial).Length != totalLength)
                throw new IOException("分段合并后的文件大小不正确。");
            using (var zip = ZipFile.OpenRead(partial))
                if (zip.Entries.Count == 0) throw new InvalidDataException("Java 压缩包为空。");
            return true;
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) throw;
            Log($"Java {major} 分段加速下载不可用，切换为断点续传模式：{ex.Message}");
            // 这里的 partial 是多段合并到一半的产物，不能当作可续传的前缀，必须丢掉后从头下。
            TryDeleteFile(partial);
            return false;
        }
        finally
        {
            foreach (string segment in segmentPaths)
                try { if (File.Exists(segment)) File.Delete(segment); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    private static bool IsJavaCompatible(string javaExe, int requiredMajor)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(javaExe, "-version") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (p == null) return false;
            string output = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd(); p.WaitForExit(5000);
            var m = System.Text.RegularExpressions.Regex.Match(output, @"version ""(?<v>\d+(?:\.\d+)*)");
            if (!m.Success) return false;
            var parts = m.Groups["v"].Value.Split('.'); int found = parts[0] == "1" && parts.Length > 1 ? int.Parse(parts[1]) : int.Parse(parts[0]);
            return found == requiredMajor;
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; }
    }

    private async void JavaManager_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window { Title = "X · Java 管理中心", Width = 1120, Height = 650, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White };
        var root = new DockPanel { Margin = new Thickness(20) };
        var title = new StackPanel();
        title.Children.Add(new TextBlock { Text = "Java 管理中心", FontSize = 25, FontWeight = FontWeights.SemiBold });
        title.Children.Add(new TextBlock { Text = "统一查看、添加、安装和管理 Java 运行环境。不同 Minecraft 版本可以使用不同主版本。",
            Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0, 5, 0, 14) });
        DockPanel.SetDock(title, Dock.Top); root.Children.Add(title);
        var list = new ListView { Margin = new Thickness(0, 0, 0, 12) };
        list.View = new System.Windows.Controls.GridView();
        var view = (System.Windows.Controls.GridView)list.View;
        view.Columns.Add(new System.Windows.Controls.GridViewColumn { Header = "Java 主版本", DisplayMemberBinding = new System.Windows.Data.Binding("Major"), Width = 105 });
        view.Columns.Add(new System.Windows.Controls.GridViewColumn { Header = "来源", DisplayMemberBinding = new System.Windows.Data.Binding("Source"), Width = 125 });
        view.Columns.Add(new System.Windows.Controls.GridViewColumn { Header = "状态", DisplayMemberBinding = new System.Windows.Data.Binding("Status"), Width = 100 });
        view.Columns.Add(new System.Windows.Controls.GridViewColumn { Header = "java.exe 路径", DisplayMemberBinding = new System.Windows.Data.Binding("Path"), Width = 440 });
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) }; DockPanel.SetDock(buttons, Dock.Bottom);
        var refresh = new Button { Content = "重新扫描" };
        var add = new Button { Content = "手动添加 Java" };
        var install = new Button { Content = "安装 Java 8 / 17 / 21 / 25" };
        var use = new Button { Content = "设为启动器优先 Java" };
        var remove = new Button { Content = "删除启动器托管 Java" };
        var repair = new Button { Content = "检查 / 修复 Java" };
        var knownVersions = _versions.Select(v => v.Id).Concat(Directory.Exists(Path.Combine(_gameDir, "versions")) ? Directory.GetDirectories(Path.Combine(_gameDir, "versions")).Select(Path.GetFileName).Where(x => !string.IsNullOrWhiteSpace(x))! : Enumerable.Empty<string>()).Distinct().ToList();
        var versionPick = new ComboBox { Width = 125, Margin = new Thickness(5), ItemsSource = knownVersions, IsEditable = true };
        var assign = new Button { Content = "指定给所选游戏版本" };
        foreach (var b in new[] { refresh, add, install, use, remove, repair }) buttons.Children.Add(b);
        buttons.Children.Add(new TextBlock { Text = "游戏版本：", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,0,0) });
        buttons.Children.Add(versionPick); buttons.Children.Add(assign);
        root.Children.Add(buttons); root.Children.Add(list);
        List<JavaEntry> entries = new();
        void Refresh()
        {
            entries = ScanJavaEntries(); list.ItemsSource = null; list.ItemsSource = entries;
            SetStatus($"Java 管理中心：发现 {entries.Count} 个 Java 环境。");
        }
        refresh.Click += (_, __) => Refresh();
        add.Click += (_, __) =>
        {
            var picker = new OpenFileDialog { Title = "选择 Java 可执行文件", Filter = "Java 可执行文件 (java.exe)|java.exe|所有文件 (*.*)|*.*" };
            if (picker.ShowDialog(win) == true)
            {
                if (!File.Exists(picker.FileName) || !TryGetJavaMajor(picker.FileName, out int major)) { MessageBox.Show(win, "所选文件不是可识别的 Java。", "添加失败"); return; }
                _javaPath = picker.FileName; SaveSettings(); Refresh(); Log($"已将 Java {major} 设置为启动器优先环境：{_javaPath}");
            }
        };
        install.Click += async (_, __) =>
        {
            var choose = new Window { Title = "安装 Java", Width = 330, Height = 180, Owner = win, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White };
            var panel = new StackPanel { Margin = new Thickness(18) }; panel.Children.Add(new TextBlock { Text = "选择要安装的 Temurin Java 主版本：", Margin = new Thickness(0,0,0,10) });
            var combo = new ComboBox { ItemsSource = new[] { "8", "17", "21", "25" }, SelectedItem = "21", Padding = new Thickness(6) }; panel.Children.Add(combo);
            var go = new Button { Content = "开始安装", Margin = new Thickness(0,12,0,0), HorizontalAlignment = HorizontalAlignment.Right }; panel.Children.Add(go); choose.Content = panel;
            go.Click += async (_, ____) => { int major = int.Parse(combo.SelectedItem?.ToString() ?? "21"); go.IsEnabled = false; try { _javaPath = await InstallJavaRuntimeAsync(major); SaveSettings(); Refresh(); MessageBox.Show(choose, $"Java {major} 安装完成。", "安装成功"); choose.Close(); } catch (Exception ex) { MessageBox.Show(choose, ex.Message, "安装失败"); } finally { go.IsEnabled = true; } };
            choose.ShowDialog();
        };
        use.Click += (_, __) => { if (list.SelectedItem is not JavaEntry entry) { MessageBox.Show(win, "请先选择一个 Java 环境。"); return; } _javaPath = entry.Path; SaveSettings(); SetStatus($"已设为优先 Java：{entry.Major}"); Log("启动器优先 Java 已设置为：" + entry.Path); };
        remove.Click += (_, __) =>
        {
            if (list.SelectedItem is not JavaEntry entry) { MessageBox.Show(win, "请先选择一个 Java 环境。"); return; }
            string managedRoot = Path.GetFullPath(Path.Combine(_gameDir, "runtime")) + Path.DirectorySeparatorChar;
            string selectedPath = Path.GetFullPath(entry.Path);
            if (!selectedPath.StartsWith(managedRoot, StringComparison.OrdinalIgnoreCase)) { MessageBox.Show(win, "为避免误删电脑已有 Java，只能删除 X 启动器 runtime 目录内托管的环境。"); return; }
            if (MessageBox.Show(win, $"确定删除这个启动器托管的 Java 环境吗？\n{entry.Path}", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            string javaHome = Directory.GetParent(Path.GetDirectoryName(entry.Path)!)?.FullName ?? "";
            // Adoptium archives may contain one nested top-level directory; remove only the matching managed major folder.
            string majorFolder = Path.Combine(_gameDir, "runtime", "temurin-" + entry.Major);
            if (Directory.Exists(majorFolder)) Directory.Delete(majorFolder, true);
            if (string.Equals(_javaPath, entry.Path, StringComparison.OrdinalIgnoreCase)) _javaPath = null;
            SaveSettings(); Refresh(); Log($"已删除启动器托管 Java {entry.Major}。");
        };
        repair.Click += async (_, __) =>
        {
            repair.IsEnabled = false;
            try
            {
                foreach (int major in new[] { 8, 17, 21, 25 })
                {
                    string folder = Path.Combine(_gameDir, "runtime", $"temurin-{major}");
                    string? exe = Directory.Exists(folder) ? Directory.GetFiles(folder, "java.exe", SearchOption.AllDirectories).FirstOrDefault(x => x.Replace('\\','/').EndsWith("/bin/java.exe", StringComparison.OrdinalIgnoreCase)) : null;
                    if (exe == null || !TryGetJavaMajor(exe, out int detectedMajor) || detectedMajor != major)
                    {
                        SetStatus($"Java {major} 缺失或校验失败，正在修复……");
                        await InstallJavaRuntimeAsync(major);
                    }
                }
                SaveSettings(); Refresh(); MessageBox.Show(win, "Java 8、17、21、25 检查完成；缺失或损坏的托管环境已尝试修复。", "检查完成");
            }
            catch (Exception ex) { MessageBox.Show(win, "Java 修复失败：" + ex.Message); }
            finally { repair.IsEnabled = true; }
        };
        assign.Click += (_, __) =>
        {
            string version = versionPick.Text.Trim(); if (string.IsNullOrWhiteSpace(version)) { MessageBox.Show(win, "请先选择或输入游戏版本号。"); return; }
            if (list.SelectedItem is not JavaEntry entry || !File.Exists(entry.Path)) { MessageBox.Show(win, "请先在上方列表选择有效 Java。"); return; }
            int required = GuessJavaMajor(version);
            using (var versionDoc = TryReadVersionMetadata(version))
                if (versionDoc != null && versionDoc.RootElement.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var jm)) required = jm.GetInt32();
            if (!IsJavaCompatible(entry.Path, required)) { MessageBox.Show(win, $"该版本元数据要求 Java {required}，当前所选 Java 主版本不匹配。"); return; }
            _versionJavaPaths[version] = entry.Path; SaveSettings(); Log($"已为 Minecraft {version} 指定 Java：{entry.Path}");
            MessageBox.Show(win, $"已为 {version} 指定 Java {entry.Major}。", "设置成功");
        };
        Refresh(); win.Content = root; win.ShowDialog();
    }

    private List<JavaEntry> ScanJavaEntries()
    {
        var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, string source) { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) candidates[path] = source; }
        Add(_javaPath, "启动器优先");
        string? home = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(home)) Add(Path.Combine(home, "bin", "java.exe"), "JAVA_HOME");
        foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) Add(Path.Combine(part.Trim('"'), "java.exe"), "系统 PATH");
        string runtime = Path.Combine(_gameDir, "runtime");
        if (Directory.Exists(runtime)) foreach (var file in Directory.GetFiles(runtime, "java.exe", SearchOption.AllDirectories)) Add(file, "X 托管运行时");
        // 注册表里登记的 JDK/JRE（64/32 位都要看）
        foreach (var candidate in RegistryJavaPaths()) Add(candidate, "注册表");
        foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "Eclipse Foundation", "Zulu", "Microsoft", "BellSoft", "Amazon Corretto", "Semeru" })
            foreach (var baseDir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                string root = Path.Combine(baseDir, vendor);
                if (!Directory.Exists(root)) continue;
                try { foreach (var file in Directory.GetFiles(root, "java.exe", SearchOption.AllDirectories)) Add(file, "系统已安装"); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            }

        foreach (var baseDir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            string adoptium = Path.Combine(baseDir, "Eclipse Adoptium");
            if (Directory.Exists(adoptium)) foreach (var file in Directory.GetFiles(adoptium, "java.exe", SearchOption.AllDirectories)) Add(file, "系统已安装");
        }
        var result = new List<JavaEntry>();
        foreach (var item in candidates)
        {
            if (TryGetJavaMajor(item.Key, out int major)) result.Add(new JavaEntry(major.ToString(), item.Value, "可用", item.Key));
            else result.Add(new JavaEntry("未知", item.Value, "无法识别", item.Key));
        }
        return result.OrderBy(x => int.TryParse(x.Major, out int n) ? n : 999).ThenBy(x => x.Source).ToList();
    }

    private static bool TryGetJavaMajor(string javaExe, out int major)
    {
        major = 0;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(javaExe, "-version") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (p == null) return false;
            string output = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(8000)) { p.Kill(true); return false; }
            var m = System.Text.RegularExpressions.Regex.Match(output, @"version ""(?<v>\d+(?:\.\d+)*)");
            if (!m.Success) return false;
            var parts = m.Groups["v"].Value.Split('.'); major = parts[0] == "1" && parts.Length > 1 ? int.Parse(parts[1]) : int.Parse(parts[0]);
            return major > 0;
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; }
    }

    /// <summary>读注册表里登记的 Java 路径（HKEY_LOCAL_MACHINE\SOFTWARE\JavaSoft\...）。</summary>
    private static IEnumerable<string> RegistryJavaPaths()
    {
        var list = new List<string>();
        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
        {
            foreach (var sub in new[] { @"SOFTWARE\JavaSoft\Java Runtime Environment", @"SOFTWARE\JavaSoft\Java Development Kit" })
            {
                try
                {
                    using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                    using var key = baseKey.OpenSubKey(sub);
                    if (key == null) continue;
                    foreach (var version in key.GetSubKeyNames())
                    {
                        using var vk = key.OpenSubKey(version);
                        if (vk?.GetValue("JavaHome") is string home && !string.IsNullOrWhiteSpace(home))
                            list.Add(Path.Combine(home, "bin", "java.exe"));
                    }
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            }
        }
        return list;
    }

    private sealed record JavaEntry(string Major, string Source, string Status, string Path);
}
