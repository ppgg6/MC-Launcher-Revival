using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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

    private sealed record SnapshotFile(string Path, DateTime Time, long Size, bool Auto)
    {
        public string Display => $"{Time:yyyy-MM-dd HH:mm:ss}  ·  {(Auto ? "自动" : "手动")}  ·  {Size / 1024d / 1024d:F1} MB";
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
                    list.Add(new SnapshotFile(f, fi.LastWriteTime, fi.Length, fi.Name.EndsWith("-auto.zip", StringComparison.OrdinalIgnoreCase)));
                }
                catch { }
            }
        }
        catch { }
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
        }

        string dir = SnapshotDirFor(versionId);
        Directory.CreateDirectory(dir);
        string zipPath = System.IO.Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + (auto ? "-auto" : "-manual") + ".zip");
        string tmp = zipPath + ".tmp";
        string? error = null;

        await Task.Run(() =>
        {
            try
            {
                using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                foreach (string name in dirs)
                {
                    try { AddZipDirectory(zip, System.IO.Path.Combine(src, name), name); }
                    catch { /* 某个目录读不了就跳过，不因为一个文件让整张快照失败 */ }
                }
                foreach (string name in files)
                {
                    try { zip.CreateEntryFromFile(System.IO.Path.Combine(src, name), name, CompressionLevel.Fastest); }
                    catch { }
                }
            }
            catch (Exception ex) { error = ex.Message; }
        });

        if (error != null) { TryDeleteFile(tmp); throw new IOException("快照失败：" + error); }

        File.Move(tmp, zipPath, true);
        PruneSnapshots(versionId);
        return true;
    }

    private static void AddZipDirectory(ZipArchive zip, string rootDir, string entryPrefix)
    {
        foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            string rel = System.IO.Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            try { zip.CreateEntryFromFile(file, entryPrefix + "/" + rel, CompressionLevel.Fastest); }
            catch { /* 被游戏占用的文件跳过 */ }
        }
    }

    private void PruneSnapshots(string versionId)
    {
        var list = ListSnapshots(versionId);
        foreach (var old in list.Skip(SnapshotKeep)) TryDeleteFile(old.Path);
    }

    /// <summary>还原：解压到临时目录 → 先给当前状态拍一张 → 用快照里的顶层目录/文件覆盖回去。</summary>
    private async Task<bool> RestoreSnapshotAsync(string versionId, string zipPath)
    {
        string dest = GameDirForVersion(versionId);
        string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "xlauncher-snapshot-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, temp, true));

            // 还原前先留一手：现在的状态也拍一张。
            try { await CreateSnapshotAsync(versionId, false); } catch { }

            foreach (string entry in Directory.GetFileSystemEntries(temp))
            {
                string name = System.IO.Path.GetFileName(entry);
                if (string.IsNullOrWhiteSpace(name) || name == ".." || name == ".") continue;
                string target = System.IO.Path.Combine(dest, name);
                if (Directory.Exists(entry))
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    Directory.Move(entry, target);
                }
                else
                {
                    File.Copy(entry, target, true);
                }
            }
            return true;
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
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
            Text = $"{id} · 快照包含 saves / config / mods 和选项文件。每次启动前自动拍一张（{AutoSnapshotCooldownMinutes} 分钟内不重复），最多保留 {SnapshotKeep} 张。",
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
            }
            catch (Exception ex) { MessageBox.Show(win, ex.Message, "快照失败"); }
            finally { snapBtn.IsEnabled = true; }
        };

        restoreBtn.Click += async (_, __) =>
        {
            if (list.SelectedItem is not SnapshotFile snap) { MessageBox.Show(win, "请先选一张快照。", "需要选择"); return; }
            var confirm = MessageBox.Show(win,
                $"确定把 {id} 的 存档/配置/模组 还原到 {snap.Time:yyyy-MM-dd HH:mm:ss} 吗？\n\n还原前会自动给当前状态再拍一张快照。",
                "确认还原", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            try
            {
                await RestoreSnapshotAsync(id, snap.Path);
                Refresh();
                SetStatus($"已还原快照：{id} @ {snap.Time:yyyy-MM-dd HH:mm}");
                MessageBox.Show(win, "还原完成。下次启动就是快照那一刻的存档 / 配置 / 模组。", "时光机");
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
