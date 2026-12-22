using System.IO;
using System.IO.Compression;
using System.Windows;
using Microsoft.Win32;

namespace MC_Launcher_Revival;

/// <summary>
/// 离线包：把 versions / libraries / assets / runtime 打成一个 zip，换电脑后「导入游戏包」解压即用。
/// 配合「精简安装」可以在学校这种慢网环境下少传不少东西。
/// </summary>
public partial class MainWindow
{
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
        try
        {
            SetStatus("正在导入离线包……");
            await Task.Run(() => ZipFile.ExtractToDirectory(dlg.FileName, _gameDir, true));
            SetStatus("离线包已导入：" + _gameDir);
            MessageBox.Show("导入完成。\n下次启动就会用这个游戏目录里的版本 / 库 / 资源。", "导入完成");
        }
        catch (Exception ex)
        {
            SetStatus("导入失败：" + ex.Message);
            MessageBox.Show("导入失败：" + ex.Message, "导入失败");
        }
    }
}
