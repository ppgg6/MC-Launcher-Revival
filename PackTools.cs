using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;

namespace MC_Launcher_Revival;

/// <summary>
/// 离线包：把 versions / libraries / assets / runtime 打成一个 zip，换电脑后「导入游戏包」解压即用。
/// 配合「精简安装」可以在学校这种慢网环境下少传不少东西。
/// </summary>
public partial class MainWindow
{
    private const int ZipMaxEntries = 200_000;
    private const long ZipMaxTotalBytes = 100L * 1024 * 1024 * 1024;   // 解压后合计最多 100 GB
    private const long ZipMaxSingleBytes = 16L * 1024 * 1024 * 1024;  // 单个文件最多 16 GB
    private const double ZipMaxRatio = 2000;                          // 压缩比超过 2000 视为可疑（防 zip bomb）

    /// <summary>
    /// 安全解压：逐条检查路径，必须落在目标目录里（拒绝 ../ 和绝对路径，防 Zip Slip）；
    /// 同名/仅大小写不同的重复条目也拒绝；同时限制文件数、单文件大小、总大小、压缩比、磁盘空间和解压耗时。
    /// </summary>
    private static void ExtractZipSafe(string zipPath, string destDir, bool overwrite = true)
    {
        string root = Path.GetFullPath(destDir);
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        using var archive = ZipFile.OpenRead(zipPath);

        // 第一遍只检查：数量、大小、压缩比、磁盘空间。
        int count = 0;
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目
            count++;
            if (count > ZipMaxEntries) throw new InvalidDataException($"压缩包内文件数超过上限（{ZipMaxEntries}）。");
            if (entry.Length > ZipMaxSingleBytes)
                throw new InvalidDataException("压缩包里单个文件过大，已拒绝解压：" + entry.FullName);
            total += entry.Length;
            if (total > ZipMaxTotalBytes)
                throw new InvalidDataException($"压缩包解压后总大小超过上限（{ZipMaxTotalBytes / (1024 * 1024 * 1024)} GB）。");
            if (entry.CompressedLength > 0 && entry.Length / (double)entry.CompressedLength > ZipMaxRatio)
                throw new InvalidDataException("压缩包里文件的压缩比异常高，已拒绝解压：" + entry.FullName);
        }
        try
        {
            string? rootPath = Path.GetPathRoot(root);
            if (!string.IsNullOrEmpty(rootPath))
            {
                var drive = new DriveInfo(rootPath);
                if (drive.IsReady && drive.AvailableFreeSpace < total + 256L * 1024 * 1024)
                    throw new IOException($"磁盘剩余空间不足：需要约 {total / 1048576d:F0} MB，剩余 {drive.AvailableFreeSpace / 1048576d:F0} MB。");
            }
        }
        catch (IOException) { throw; }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }

        // 第二遍真正解压：路径穿越、重复条目、耗时上限。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watch = new Stopwatch();
        watch.Start();
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目，按需创建
            if (watch.Elapsed > TimeSpan.FromMinutes(30)) throw new TimeoutException("解压超时（超过 30 分钟），已中止。");
            string name = entry.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("压缩包里有越界路径，已拒绝解压：" + entry.FullName);
            if (!seen.Add(full))
                throw new InvalidDataException("压缩包里有重复文件，已拒绝解压：" + entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            entry.ExtractToFile(full, overwrite);
        }
    }

    private async void ExportPack_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "X 启动器离线包 (*.zip)|*.zip",
            FileName = $"XLauncher-离线包-{DateTime.Now:yyyyMMdd}.zip"
        };
        if (dlg.ShowDialog() != true) return;
        string outPath = dlg.FileName;
        try
        {
            SetStatus("正在打包游戏目录（versions / libraries / assets / runtime）……");
            await Task.Run(() =>
            {
                string tmp = outPath + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    foreach (string d in new[] { "versions", "libraries", "assets", "runtime" })
                    {
                        string dir = Path.Combine(_gameDir, d);
                        if (Directory.Exists(dir)) AddZipDirectory(zip, dir, d);
                    }
                    var entry = zip.CreateEntry("xlauncher-pack.txt");
                    using var sw = new StreamWriter(entry.Open());
                    sw.Write("version=" + (typeof(App).Assembly.GetName().Version?.ToString() ?? "0") + "\ncreated=" + DateTime.Now.ToString("O") + "\n");
                }
                File.Move(tmp, outPath, true);
            });
            SetStatus("离线包已导出：" + outPath);
            MessageBox.Show("离线包导出好了：\n" + outPath + "\n\n到另一台电脑解压到游戏目录，或点「导入游戏包」。", "导出完成");
        }
        catch (Exception ex)
        {
            SetStatus("导出失败：" + ex.Message);
            MessageBox.Show("导出失败：" + ex.Message, "导出失败");
        }
    }

    private async void ImportPack_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "X 启动器离线包 (*.zip)|*.zip" };
        if (dlg.ShowDialog() != true) return;
        string gameDir = _gameDir;
        string temp = "";
        try
        {
            SetStatus("正在检查离线包……");
            var (fileCount, tops) = await Task.Run(() => InspectPackZip(dlg.FileName));
            if (fileCount == 0) throw new InvalidDataException("这个压缩包里没有可导入的文件。");
            if (MessageBox.Show($"离线包含 {fileCount} 个文件（{string.Join(" / ", tops)}）。\n\n将导入到：\n{gameDir}\n\n同名目录会先留备份、失败自动还原。继续吗？",
                    "确认导入离线包", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

            SetStatus("正在解压离线包到临时目录并校验……");
            string trimmed = gameDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(trimmed) ?? throw new InvalidOperationException("游戏目录太靠根，无法导入离线包。");
            Directory.CreateDirectory(parent);
            temp = Path.Combine(parent, ".xlauncher-pack-" + Guid.NewGuid().ToString("N"));
            await Task.Run(() => ExtractZipSafe(dlg.FileName, temp));

            // 事务式导入：先解到临时目录，再逐个顶层目录换入；旧内容改名留底，全部成功后才删，失败回滚。
            var backups = new List<(string Target, string Backup)>();
            var placed = new List<string>();
            try
            {
                foreach (string entry in Directory.GetFileSystemEntries(temp))
                {
                    string name = Path.GetFileName(entry);
                    if (string.IsNullOrWhiteSpace(name) || name == "xlauncher-pack.txt") continue;
                    string target = Path.Combine(gameDir, name);
                    string backup = target + ".xlauncher-old-" + Guid.NewGuid().ToString("N");
                    if (Directory.Exists(target)) { Directory.Move(target, backup); backups.Add((target, backup)); }
                    else if (File.Exists(target)) { File.Move(target, backup); backups.Add((target, backup)); }
                    if (Directory.Exists(entry)) Directory.Move(entry, target);
                    else File.Move(entry, target);
                    placed.Add(target);
                }
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex);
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

            SetStatus("离线包已导入：" + gameDir);
            MessageBox.Show("导入完成。\n下次启动就会用这个游戏目录里的版本 / 库 / 资源。", "导入完成");
        }
        catch (Exception ex)
        {
            SetStatus("导入失败：" + ex.Message);
            MessageBox.Show("导入失败：" + ex.Message, "导入失败");
        }
        finally
        {
            try { if (temp.Length > 0 && Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    /// <summary>检查离线包：顶层只允许 versions / libraries / assets / runtime（以及标记文件），返回文件数和顶层名。</summary>
    private static (int Files, List<string> Tops) InspectPackZip(string zipPath)
    {
        var tops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            string name = entry.FullName.Replace('\\', '/');
            string top = name.Split('/')[0];
            if (top.Length == 0) continue;
            bool marker = top.Equals("xlauncher-pack.txt", StringComparison.OrdinalIgnoreCase);
            bool allowed = marker
                || top.Equals("versions", StringComparison.OrdinalIgnoreCase)
                || top.Equals("libraries", StringComparison.OrdinalIgnoreCase)
                || top.Equals("assets", StringComparison.OrdinalIgnoreCase)
                || top.Equals("runtime", StringComparison.OrdinalIgnoreCase);
            if (!allowed) throw new InvalidDataException("离线包里有不认识的顶层内容：" + top);
            if (!marker) { tops.Add(top); count++; }
        }
        return (count, tops.ToList());
    }
}
