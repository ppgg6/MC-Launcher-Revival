using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace MC_Launcher_Revival;

/// <summary>
/// 实例时光机：启动前自动给「存档 / 配置 / 模组」拍快照，坏了能回滚到之前的时间点。
/// 快照存在 %AppData%/XLauncher/snapshots/&lt;版本 id&gt;/*.zip，每版本保留最近 5 张。
/// </summary>
public partial class MainWindow
{
    private static readonly string[] SnapshotDirs = { "saves", "config", "mods" };
    private static readonly string[] SnapshotFiles = { "options.txt", "optionsshaders.txt", "servers.dat", "iris.properties" };
    private const int SnapshotKeep = 5;
    private const int AutoSnapshotCooldownMinutes = 20;
    private int _lastSnapshotAdded;
    private List<string> _lastSnapshotSkipped = new();

    private sealed record SnapshotFile(string Path, DateTime Time, long Size, bool Auto, bool Partial)
    {
        public string Display => $"{Time:yyyy-MM-dd HH:mm:ss}  ·  {(Auto ? "自动" : "手动")}{(Partial ? " · 不完整" : "")}  ·  {Size / 1024d / 1024d:F1} MB";
    }

    private string SnapshotRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XLauncher", "snapshots");

    private string SnapshotDirFor(string versionId) => Path.Combine(SnapshotRoot, SafeFileName(versionId));

    private static string SafeFileName(string s)
    {
        foreach (char c in System.IO.Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return string.IsNullOrWhiteSpace(s) ? "default" : s;
    }

    private List<SnapshotFile> ListSnapshots(string versionId)
    {
        string dir = SnapshotDirFor(versionId);
        var list = new List<SnapshotFile>();
        if (!Directory.Exists(dir)) return list;
        try
        {
            foreach (string f in Directory.EnumerateFiles(dir, "*.zip"))
            {
                try
                {
                    var fi = new FileInfo(f);
                    bool isAuto = fi.Name.Contains("-auto", StringComparison.OrdinalIgnoreCase);
                    bool isPartial = fi.Name.Contains("-partial", StringComparison.OrdinalIgnoreCase);
                    list.Add(new SnapshotFile(f, fi.LastWriteTime, fi.Length, isAuto, isPartial));
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            }
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        list.Sort((a, b) => b.Time.CompareTo(a.Time));
        return list;
    }

    /// <summary>拍一张快照。auto=true 时 20 分钟内已拍过就跳过（免得每次启动都压一遍）。</summary>
    private async Task<bool> CreateSnapshotAsync(string versionId, bool auto)
    {
        string src = GameDirForVersion(versionId);
        if (!Directory.Exists(src)) return false;

        var dirs = SnapshotDirs.Where(d => Directory.Exists(System.IO.Path.Combine(src, d))).ToList();
        var files = SnapshotFiles.Where(f => File.Exists(System.IO.Path.Combine(src, f))).ToList();
        if (dirs.Count == 0 && files.Count == 0) return false;

        if (auto)
        {
            var latest = ListSnapshots(versionId).FirstOrDefault();
            if (latest != null && (DateTime.Now - latest.Time).TotalMinutes < AutoSnapshotCooldownMinutes) return false;
            // 和上一张快照的文件清单（路径 + 大小 + 修改时间）完全一样 → 不重复压整份存档。
            if (latest != null && ReadSnapshotManifest(latest.Path) is { } lastManifest && lastManifest.Signature == SnapshotSignature(src))
            {
                Log($"时光机：{versionId} 自上次快照没有变化，跳过自动快照。");
                return false;
            }
        }

        string dir = SnapshotDirFor(versionId);
        Directory.CreateDirectory(dir);
        string zipPath = System.IO.Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + (auto ? "-auto" : "-manual") + ".zip");
        string tmp = zipPath + ".tmp";
        string? error = null;
        int added = 0;
        var skipped = new List<string>();

        await Task.Run(() =>
        {
            try
            {
                using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                foreach (string name in dirs)
                {
                    try { added += AddZipDirectory(zip, System.IO.Path.Combine(src, name), name, skipped); }
                    catch (Exception __ex) { ErrorLog.Swallowed(__ex); skipped.Add(name + "/（整个目录读不了）"); }
                }
                foreach (string name in files)
                {
                    try
                    {
                        string p = System.IO.Path.Combine(src, name);
                        zip.CreateEntryFromFile(p, name, SnapshotCompressionFor(p));
                        added++;
                    }
                    catch (Exception __ex) { ErrorLog.Swallowed(__ex); skipped.Add(name); }
                }
            }
            catch (Exception ex) { error = ex.Message; }
        });

        if (error != null) { TryDeleteFile(tmp); throw new IOException("快照失败：" + error); }

        _lastSnapshotAdded = added;
        _lastSnapshotSkipped = skipped;
        // 有文件没备份进去 → 文件名里明确标 “-partial”，列表里也会显示“不完整”。
        if (skipped.Count > 0) zipPath = zipPath[..^4] + "-partial.zip";
        File.Move(tmp, zipPath, true);
        try
        {
            var entryNames = new List<string>();
            using (var z = ZipFile.OpenRead(zipPath))
                foreach (var e in z.Entries)
                    if (!string.IsNullOrEmpty(e.Name)) entryNames.Add(e.FullName);
            WriteAllTextAtomic(ManifestPath(zipPath), JsonSerializer.Serialize(new
            {
                signature = SnapshotSignature(src),   // 源目录当时的状态（用于判断“有没有变”）
                complete = skipped.Count == 0,        // 有没有文件被跳过
                skipped,                               // 跳过了哪些
                fileCount = entryNames.Count,
                files = entryNames                     // 实际进包的文件清单（恢复前可核对）
            }));
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        PruneSnapshots(versionId);
        string skipText = skipped.Count > 0 ? $"，跳过 {skipped.Count} 个读不了/被占用的文件：{string.Join("、", skipped.Take(5))}" : "";
        Log($"时光机快照 {versionId}：写入 {added} 个文件{skipText}");
        return true;
    }

    private static int AddZipDirectory(ZipArchive zip, string rootDir, string entryPrefix, List<string> skipped)
    {
        int added = 0;
        foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            string rel = System.IO.Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            try
            {
                zip.CreateEntryFromFile(file, entryPrefix + "/" + rel, SnapshotCompressionFor(file));
                added++;
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); skipped.Add(entryPrefix + "/" + rel); }   // 被游戏占用的文件跳过，但要记下来告诉用户
        }
        return added;
    }

    private static string ManifestPath(string zipPath) => zipPath + ".manifest";

    private sealed record SnapshotManifest(string Signature, bool Complete, List<string> Skipped, List<string> Files);

    /// <summary>
    /// 读快照清单（JSON）。兼容旧版清单（纯文本签名 → 视为完整、无文件列表）；
    /// 文件不存在/解析失败返回 null。
    /// </summary>
    private static SnapshotManifest? ReadSnapshotManifest(string zipPath)
    {
        try
        {
            string mp = ManifestPath(zipPath);
            if (!File.Exists(mp)) return null;
            string text = File.ReadAllText(mp).Trim();
            if (text.Length == 0) return null;
            if (!text.StartsWith("{", StringComparison.Ordinal))
                return new SnapshotManifest(text, true, new List<string>(), new List<string>());
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            string sig = r.TryGetProperty("signature", out var s) ? s.GetString() ?? "" : "";
            bool complete = !r.TryGetProperty("complete", out var c) || c.ValueKind != JsonValueKind.False;
            List<string> skipped = r.TryGetProperty("skipped", out var sk) && sk.ValueKind == JsonValueKind.Array
                ? sk.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                : new List<string>();
            List<string> files = r.TryGetProperty("files", out var fl) && fl.ValueKind == JsonValueKind.Array
                ? fl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                : new List<string>();
            return new SnapshotManifest(sig, complete, skipped, files);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return null; }
    }

    /// <summary>快照范围（saves / config / mods / 选项文件）的轻量指纹：相对路径 + 大小 + 修改时间。用来判断“有没有变”。</summary>
    private static string SnapshotSignature(string src)
    {
        var lines = new List<string>();
        try
        {
            foreach (string name in SnapshotDirs)
            {
                string root = System.IO.Path.Combine(src, name);
                if (!Directory.Exists(root)) continue;
                foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        lines.Add(System.IO.Path.GetRelativePath(src, f).Replace('\\', '/') + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks);
                    }
                    catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                }
            }
            foreach (string name in SnapshotFiles)
            {
                string p = System.IO.Path.Combine(src, name);
                if (!File.Exists(p)) continue;
                try
                {
                    var fi = new FileInfo(p);
                    lines.Add(name + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks);
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            }
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        lines.Sort(StringComparer.Ordinal);
        byte[] digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines)));
        return Convert.ToHexString(digest);
    }

    /// <summary>本来就是压缩格式的文件用“仅存储”写进快照，不再白费 CPU 二次压缩。</summary>
    private static CompressionLevel SnapshotCompressionFor(string file)
    {
        string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
        return ext is ".zip" or ".jar" or ".7z" or ".rar" or ".gz" or ".xz" or ".bz2" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif"
            or ".mp3" or ".ogg" or ".mp4" or ".mkv" or ".webm" or ".m4a" or ".woff" or ".woff2"
            ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
    }

    private void PruneSnapshots(string versionId)
    {
        var list = ListSnapshots(versionId);
        foreach (var old in list.Skip(SnapshotKeep)) { TryDeleteFile(old.Path); TryDeleteFile(ManifestPath(old.Path)); }
    }

    /// <summary>
    /// 还原：解压到游戏目录同盘的临时目录 → 先给当前状态拍一张 → 旧目录先改名备份、
    /// 新内容搬进来；中途失败自动回滚，全部成功后才删备份。
    /// 以前解压到系统临时目录再搬：游戏在 D 盘、临时目录在 C 盘时跨盘 Move 会失败，
    /// 而那时旧目录已经被删掉了。
    /// </summary>
    private async Task<bool> RestoreSnapshotAsync(string versionId, string zipPath, bool merge = false)
    {
        string dest = GameDirForVersion(versionId);
        string parent = System.IO.Path.GetDirectoryName(dest) ?? dest;
        Directory.CreateDirectory(dest);

        // 快照清单和压缩包对不上（缺文件）就拒绝还原，别拿不完整的存档进一步覆盖。
        var manifest = ReadSnapshotManifest(zipPath);
        if (manifest != null && manifest.Files.Count > 0)
        {
            using var check = ZipFile.OpenRead(zipPath);
            var have = new HashSet<string>(check.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName), StringComparer.OrdinalIgnoreCase);
            var missing = manifest.Files.Where(f => !have.Contains(f)).ToList();
            if (missing.Count > 0)
                throw new InvalidDataException($"快照清单与压缩包不一致：缺少 {missing.Count} 个文件（例如 {missing[0]}）。为安全起见拒绝还原。");
        }

        string temp = System.IO.Path.Combine(parent, ".xlauncher-restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 恢复前先把 ZIP 完整读一遍（逐条解压校验 CRC）——坏包不能在删了旧目录之后才发现。
            await Task.Run(() =>
            {
                using var check = ZipFile.OpenRead(zipPath);
                var buf = new byte[81920];
                foreach (var entry in check.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    using var es = entry.Open();
                    while (es.Read(buf, 0, buf.Length) > 0) { }
                }
            });
            await Task.Run(() => ExtractZipSafe(zipPath, temp));

            // 还原前先留一手；快照失败就中止。
            try { await CreateSnapshotAsync(versionId, false); }
            catch (Exception ex) { throw new IOException("还原前自动快照失败，已中止还原：" + ex.Message, ex); }

            if (merge)
            {
                // 合并恢复：只用快照里的文件覆盖同名文件，目标目录里快照没有的文件保持不动。
                var mergeBackups = new List<(string Target, string Backup)>();
                var mergePlaced = new List<string>();
                try
                {
                    foreach (string file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
                    {
                        string rel = System.IO.Path.GetRelativePath(temp, file);
                        string target = System.IO.Path.Combine(dest, rel);
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                        if (File.Exists(target))
                        {
                            string backup = target + ".xlauncher-old-" + Guid.NewGuid().ToString("N");
                            File.Move(target, backup);
                            mergeBackups.Add((target, backup));
                        }
                        File.Move(file, target);
                        mergePlaced.Add(target);
                    }
                    using var vmerge = ZipFile.OpenRead(zipPath);
                    foreach (var entry in vmerge.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string vp = System.IO.Path.Combine(dest, entry.FullName.Replace('/', System.IO.Path.DirectorySeparatorChar));
                        if (!File.Exists(vp) || new FileInfo(vp).Length != entry.Length)
                            throw new IOException("合并恢复后校验失败，已回滚：" + entry.FullName);
                    }
                }
                catch (Exception __ex)
                {
                    ErrorLog.Swallowed(__ex);
                    foreach (string p in mergePlaced) TryDeletePath(p);
                    foreach (var (target, backup) in mergeBackups)
                    {
                        try { if (File.Exists(backup)) File.Move(backup, target); }
                        catch (Exception __ex2) { ErrorLog.Swallowed(__ex2); }
                    }
                    throw;
                }
                foreach (var (_, backup) in mergeBackups) TryDeletePath(backup);
                Log($"合并恢复完成：{versionId}（只覆盖了快照里有的文件，其它文件保持不动）。");
                return true;
            }

            // 完整恢复：快照里的顶层目录/文件整体替换，快照之外的其它顶层文件不动。
            var backups = new List<(string Target, string Backup)>();
            var placed = new List<string>();
            try
            {
                foreach (string entry in Directory.GetFileSystemEntries(temp))
                {
                    string name = System.IO.Path.GetFileName(entry);
                    if (string.IsNullOrWhiteSpace(name) || name == ".." || name == ".") continue;
                    string target = System.IO.Path.Combine(dest, name);
                    string backup = target + ".xlauncher-old-" + Guid.NewGuid().ToString("N");
                    if (Directory.Exists(target)) { Directory.Move(target, backup); backups.Add((target, backup)); }
                    else if (File.Exists(target)) { File.Move(target, backup); backups.Add((target, backup)); }
                    if (Directory.Exists(entry)) Directory.Move(entry, target);
                    else File.Move(entry, target);
                    placed.Add(target);
                }

                using var verify = ZipFile.OpenRead(zipPath);
                int restoredFiles = 0;
                foreach (var entry in verify.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string p = System.IO.Path.Combine(dest, entry.FullName.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    if (!File.Exists(p) || new FileInfo(p).Length != entry.Length)
                        throw new IOException("还原后校验失败，已回滚：" + entry.FullName);
                    restoredFiles++;
                }
                Log($"完整恢复校验通过：{versionId}，{restoredFiles} 个文件。");
            }
            catch (Exception __ex)
            {
                ErrorLog.Swallowed(__ex);
                foreach (string p in placed) TryDeletePath(p);
                foreach (var (target, backup) in backups)
                {
                    try
                    {
                        if (Directory.Exists(backup)) Directory.Move(backup, target);
                        else if (File.Exists(backup)) File.Move(backup, target);
                    }
                    catch (Exception __ex2) { ErrorLog.Swallowed(__ex2); }
                }
                throw;
            }
            foreach (var (_, backup) in backups) TryDeletePath(backup);
            return true;
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    private static void TryDeletePath(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
    }

    private void TimeMachine_Click(object sender, RoutedEventArgs e)
    {
        string id = SelectedVersionId();
        if (string.IsNullOrWhiteSpace(id)) { MessageBox.Show("请先在版本列表里选中一个版本。", "需要选择版本"); return; }

        var win = new Window
        {
            Title = "X · 实例时光机 — " + id, Width = 760, Height = 560, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White
        };

        var panel = new DockPanel { Margin = new Thickness(20) };

        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = "实例时光机", FontSize = 24, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = $"{id} · 快照包含 saves / config / mods 和选项文件。每次启动前自动拍一张（{AutoSnapshotCooldownMinutes} 分钟内不重复、内容没变也会跳过），最多保留 {SnapshotKeep} 张。还原只覆盖这些内容，快照之外的其它文件不会被动。",
            Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0, 5, 0, 12), TextWrapping = TextWrapping.Wrap
        });
        DockPanel.SetDock(head, Dock.Top);
        panel.Children.Add(head);

        var list = new ListBox { DisplayMemberPath = "Display" };

        var bottom = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var snapBtn = new Button { Content = "立即快照", Padding = new Thickness(14, 8, 14, 8) };
        var restoreBtn = new Button { Content = "还原所选", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
        var delBtn = new Button { Content = "删除所选", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
        var openBtn = new Button { Content = "打开文件夹", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
        bottom.Children.Add(snapBtn);
        bottom.Children.Add(restoreBtn);
        bottom.Children.Add(delBtn);
        bottom.Children.Add(openBtn);
        DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(bottom);

        panel.Children.Add(list);

        void Refresh()
        {
            var items = ListSnapshots(id);
            list.ItemsSource = items;
            if (items.Count > 0) list.SelectedIndex = 0;
        }

        snapBtn.Click += async (_, __) =>
        {
            snapBtn.IsEnabled = false;
            try
            {
                bool ok = await CreateSnapshotAsync(id, false);
                Refresh();
                if (!ok) MessageBox.Show(win, "没有可快照的内容（saves / config / mods 都不存在）。", "时光机");
                else
                {
                    string skippedText = _lastSnapshotSkipped.Count > 0
                        ? $"\n\n有 {_lastSnapshotSkipped.Count} 个文件读不了/被占用，已跳过：\n{string.Join("\n", _lastSnapshotSkipped.Take(8))}"
                        : "";
                    MessageBox.Show(win, $"快照完成：写入 {_lastSnapshotAdded} 个文件。" + skippedText, "时光机");
                }
            }
            catch (Exception ex) { MessageBox.Show(win, ex.Message, "快照失败"); }
            finally { snapBtn.IsEnabled = true; }
        };

        restoreBtn.Click += async (_, __) =>
        {
            if (list.SelectedItem is not SnapshotFile snap) { MessageBox.Show(win, "请先选一张快照。", "需要选择"); return; }
            var manifest = ReadSnapshotManifest(snap.Path);
            bool incomplete = snap.Partial || (manifest != null && !manifest.Complete);
            if (incomplete)
            {
                string skippedText = manifest != null && manifest.Skipped.Count > 0
                    ? "\n\n生成快照时有文件没读进来（例如：" + string.Join("、", manifest.Skipped.Take(5)) + "）。"
                    : "";
                if (MessageBox.Show(win,
                        $"⚠ 这张快照不完整：生成时有文件缺失。{skippedText}\n\n不完整快照可能让对应文件回到旧版本或被删掉。仍要还原吗？",
                        "快照不完整", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            }
            var mode = MessageBox.Show(win,
                $"把 {id} 的 存档/配置/模组 还原到 {snap.Time:yyyy-MM-dd HH:mm:ss} 吗？\n\n还原前会自动给当前状态再拍一张快照。\n\n【是】完整恢复：用快照整体替换 saves / config / mods\n【否】合并恢复：只覆盖快照里有的文件，其他文件保持不动\n【取消】不还原\n\n（快照之外的其它顶层文件都不会被动。）",
                "选择恢复方式", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (mode == MessageBoxResult.Cancel) return;
            bool merge = mode == MessageBoxResult.No;
            try
            {
                await RestoreSnapshotAsync(id, snap.Path, merge);
                Refresh();
                SetStatus($"已{(merge ? "合并恢复" : "完整恢复")}快照：{id} @ {snap.Time:yyyy-MM-dd HH:mm}");
                MessageBox.Show(win, $"{(merge ? "合并恢复" : "完整恢复")}完成。下次启动就是快照那一刻的存档 / 配置 / 模组。", "时光机");
            }
            catch (Exception ex)
            {
                MessageBox.Show(win, "还原失败：" + ex.Message + "\n\n如果游戏正在运行，请先退出游戏。", "还原失败");
            }
        };

        delBtn.Click += (_, __) =>
        {
            if (list.SelectedItem is not SnapshotFile snap) { MessageBox.Show(win, "请先选一张快照。", "需要选择"); return; }
            if (MessageBox.Show(win, $"删除这张快照吗？\n\n{snap.Display}", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            TryDeleteFile(snap.Path);
            Refresh();
        };

        openBtn.Click += (_, __) =>
        {
            try
            {
                string dir = SnapshotDirFor(id);
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(win, "打不开文件夹：" + ex.Message, "错误"); }
        };

        Refresh();
        win.Content = panel;
        win.ShowDialog();
    }
}
