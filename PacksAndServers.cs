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

    /// <summary>读取最近的崩溃报告/日志，给出中文结论，而不是让玩家自己看堆栈。</summary>
    /// <summary>资源包 / 光影包管理：列出目录，双击切换启用，支持导入与删除。</summary>
    private void ResourcePacks_Click(object sender, RoutedEventArgs e)
    {
        string baseDir = GameDirForVersion(SelectedVersionId());
        var win = new Window
        {
            Title = "X · 资源包与光影", Width = 760, Height = 560, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White
        };
        var tabs = new TabControl { Margin = new Thickness(16) };
        tabs.Items.Add(BuildPackTab(win, Path.Combine(baseDir, "resourcepacks"), "资源包", new[] { ".zip" }));
        tabs.Items.Add(BuildPackTab(win, Path.Combine(baseDir, "shaderpacks"), "光影包", new[] { ".zip" }));
        win.Content = tabs;
        win.ShowDialog();
    }

    private TabItem BuildPackTab(Window owner, string dir, string title, string[] extensions)
    {
        var list = new ListBox { Height = 380, Margin = new Thickness(0, 10, 0, 10) };
        var status = new TextBlock { Foreground = Brushes.Gray, Margin = new Thickness(2, 0, 0, 0) };
        var panel = new DockPanel { Margin = new Thickness(14) };
        var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        void Refresh()
        {
            Directory.CreateDirectory(dir);
            list.Items.Clear();
            foreach (var f in Directory.GetFiles(dir).Where(f => extensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase) || f.EndsWith(ext + ".disabled", StringComparison.OrdinalIgnoreCase))).OrderBy(f => Path.GetFileName(f)))
                list.Items.Add(Path.GetFileName(f));
            status.Text = $"{list.Items.Count} 个 · {dir}";
        }

        var toggle = new Button { Content = "启用 / 停用", Margin = new Thickness(0, 0, 8, 0) };
        toggle.Click += (_, __) =>
        {
            if (list.SelectedItem is not string name) return;
            string path = Path.Combine(dir, name);
            try
            {
                if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                    File.Move(path, Path.Combine(dir, name[..^9]), true);
                else
                    File.Move(path, path + ".disabled", true);
                Refresh();
            }
            catch (Exception ex) { MessageBox.Show(owner, "操作失败：" + ex.Message); }
        };

        var import = new Button { Content = "导入", Margin = new Thickness(0, 0, 8, 0) };
        import.Click += (_, __) =>
        {
            var dlg = new OpenFileDialog { Filter = "压缩包 (*.zip)|*.zip", Multiselect = true };
            if (dlg.ShowDialog() != true) return;
            Directory.CreateDirectory(dir);
            foreach (var f in dlg.FileNames) { try { File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); } }
            Refresh();
        };

        var remove = new Button { Content = "删除", Margin = new Thickness(0, 0, 8, 0) };
        remove.Click += (_, __) =>
        {
            if (list.SelectedItem is not string name) return;
            if (MessageBox.Show(owner, $"确定删除 {name} 吗？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { File.Delete(Path.Combine(dir, name)); Refresh(); } catch (Exception ex) { MessageBox.Show(owner, "删除失败：" + ex.Message); }
        };

        var open = new Button { Content = "打开文件夹" };
        open.Click += (_, __) => { try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true }); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); } };

        foreach (var b in new[] { toggle, import, remove, open }) buttons.Children.Add(b);
        DockPanel.SetDock(buttons, Dock.Top); panel.Children.Add(buttons);
        DockPanel.SetDock(status, Dock.Bottom); panel.Children.Add(status);
        panel.Children.Add(list);
        Refresh();
        return new TabItem { Header = title, Content = panel };
    }

    /// <summary>服务器收藏：存 servers.json，可复制地址、启动游戏后手动粘贴。</summary>
    private void Servers_Click(object sender, RoutedEventArgs e)
    {
        string file = Path.Combine(_gameDir, "xlauncher-servers.json");
        List<ServerEntry> entries = new();
        try
        {
            if (File.Exists(file)) entries = JsonSerializer.Deserialize<List<ServerEntry>>(File.ReadAllText(file)) ?? new();
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }

        var win = new Window
        {
            Title = "X · 服务器收藏", Width = 620, Height = 480, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White
        };
        var list = new ListBox { Height = 300, DisplayMemberPath = "Display", Margin = new Thickness(0, 10, 0, 10) };
        var nameBox = new TextBox { Width = 150, Margin = new Thickness(0, 0, 8, 0) };
        var addrBox = new TextBox { Width = 260, Margin = new Thickness(0, 0, 8, 0) };
        var status = new TextBlock { Foreground = Brushes.Gray };

        void Save()
        {
            try { File.WriteAllText(file, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true })); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
        void Refresh()
        {
            list.ItemsSource = null;
            list.ItemsSource = entries.ToList();
            status.Text = $"{entries.Count} 个服务器 · {file}";
        }

        var add = new Button { Content = "添加" };
        add.Click += (_, __) =>
        {
            string addr = addrBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(addr)) { MessageBox.Show(win, "地址不能为空。"); return; }
            entries.Add(new ServerEntry { Name = string.IsNullOrWhiteSpace(nameBox.Text) ? addr : nameBox.Text.Trim(), Address = addr });
            Save(); Refresh(); nameBox.Clear(); addrBox.Clear();
        };
        var del = new Button { Content = "删除", Margin = new Thickness(8, 0, 0, 0) };
        del.Click += (_, __) =>
        {
            if (list.SelectedItem is not ServerEntry se) return;
            entries.RemoveAll(x => x.Address == se.Address && x.Name == se.Name);
            Save(); Refresh();
        };
        var copy = new Button { Content = "复制地址", Margin = new Thickness(8, 0, 0, 0) };
        copy.Click += (_, __) =>
        {
            if (list.SelectedItem is not ServerEntry se) return;
            try { System.Windows.Clipboard.SetText(se.Address); status.Text = "已复制：" + se.Address; } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        };

        var sync = new Button { Content = "同步到游戏（覆盖 servers.dat）", Margin = new Thickness(8, 0, 0, 0) };
        sync.Click += (_, __) =>
        {
            if (entries.Count == 0) { MessageBox.Show(win, "先添加几个服务器。"); return; }
            try
            {
                string target = Path.Combine(_gameDir, "servers.dat");
                Directory.CreateDirectory(_gameDir);
                if (File.Exists(target)) File.Copy(target, target + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true);
                WriteAllBytesAtomic(target, BuildServersDat(entries));
                status.Text = "已写入 " + target + "（原文件已备份）";
                Log("服务器列表已写入 servers.dat：" + entries.Count + " 个");
            }
            catch (Exception ex) { MessageBox.Show(win, "写入失败：" + ex.Message); }
        };

        var form = new WrapPanel();
        form.Children.Add(nameBox); form.Children.Add(addrBox); form.Children.Add(add); form.Children.Add(del); form.Children.Add(copy); form.Children.Add(sync);
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock { Text = "服务器收藏", FontSize = 22, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock { Text = "这里只做收藏与复制；进游戏后在「多人游戏」里粘贴地址。", Foreground = Brushes.Gray, Margin = new Thickness(0, 6, 0, 0) });
        root.Children.Add(form); root.Children.Add(list); root.Children.Add(status);
        win.Content = root;
        Refresh();
        win.ShowDialog();
    }

    /// <summary>写 Minecraft 的 servers.dat（NBT + gzip）。字符串长度是 NBT 的 ushort，不是 .NET 的 7-bit。</summary>
    private static byte[] BuildServersDat(List<ServerEntry> servers)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
        using (var w = new BinaryWriter(gz, System.Text.Encoding.UTF8))
        {
            void Str(string v)
            {
                byte[] b = System.Text.Encoding.UTF8.GetBytes(v);
                w.Write((short)b.Length);
                w.Write(b);
            }

            w.Write((byte)10); Str("");        // root compound
            w.Write((byte)9); Str("servers");  // list
            w.Write((byte)10);                 // element: compound
            w.Write(servers.Count);
            foreach (var s in servers)
            {
                w.Write((byte)8); Str("name"); Str(s.Name);
                w.Write((byte)8); Str("ip"); Str(s.Address);
                w.Write((byte)1); Str("acceptTextures"); w.Write((byte)1);
                w.Write((byte)0);
            }
            w.Write((byte)0);                  // end root
        }
        return ms.ToArray();
    }

    private sealed class ServerEntry
    {
        public string Name { get; set; } = "";
        public string Address { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        public string Display => $"{Name}  —  {Address}";
    }
}
