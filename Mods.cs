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

    private void Mods_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _gameDir = string.IsNullOrWhiteSpace(GameDirectoryText.Text) ? _gameDir : GameDirectoryText.Text.Trim();
            string modsDir = Path.Combine(GameDirForVersion(SelectedVersionId()), "mods");
            Directory.CreateDirectory(modsDir);
            var files = Directory.GetFiles(modsDir).Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)).ToList();
            var window = new Window { Title = "模组管理 · MC Launcher Revival", Width = 650, Height = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, Background = System.Windows.Media.Brushes.White };
            var root = new DockPanel { Margin = new Thickness(16) };
            var info = new TextBlock { Text = "模组目录：" + modsDir + "\n把 Forge / Fabric 模组 .jar 文件放入此目录。双击列表可启用或禁用模组。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) };
            DockPanel.SetDock(info, Dock.Top); root.Children.Add(info);
            var buttons = new WrapPanel { Margin = new Thickness(0,12,0,0) }; DockPanel.SetDock(buttons, Dock.Bottom);
            var list = new ListBox();
            void Refresh() { list.Items.Clear(); foreach (var f in Directory.GetFiles(modsDir).Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))) list.Items.Add(Path.GetFileName(f)); }
            list.MouseDoubleClick += (_,__) => { if (list.SelectedItem is string name) { string oldPath = Path.Combine(modsDir,name); string newPath = name.EndsWith(".disabled",StringComparison.OrdinalIgnoreCase) ? oldPath[..^9] : oldPath + ".disabled"; File.Move(oldPath,newPath,true); Refresh(); } };
            var open = new Button { Content = "打开模组文件夹", Margin = new Thickness(0,0,8,0), Padding = new Thickness(12,7,12,7) };
            open.Click += (_,__) => Process.Start(new ProcessStartInfo(modsDir) { UseShellExecute = true });
            var forge = new Button { Content = "Forge 官方下载", Margin = new Thickness(0,0,8,0), Padding = new Thickness(12,7,12,7) };
            forge.Click += (_,__) => Process.Start(new ProcessStartInfo("https://files.minecraftforge.net/") { UseShellExecute = true });
            var import = new Button { Content = "导入模组", Margin = new Thickness(0,0,8,0), Padding = new Thickness(12,7,12,7) };
            import.Click += (_,__) => { var picker = new OpenFileDialog { Filter = "Minecraft 模组 (*.jar)|*.jar", Multiselect = true }; if (picker.ShowDialog() == true) { foreach (var f in picker.FileNames) { string dest = Path.Combine(modsDir, Path.GetFileName(f)); File.Copy(f, dest, true); } Refresh(); } };
            var remove = new Button { Content = "删除选中模组", Margin = new Thickness(0,0,8,0), Padding = new Thickness(12,7,12,7) };
            remove.Click += (_,__) =>
            {
                if (list.SelectedItem is not string name) return;
                if (MessageBox.Show(window, $"确定删除这个模组文件吗？\n{name}", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { File.Delete(Path.Combine(modsDir, name)); Refresh(); Log("已删除模组：" + name); }
                catch (Exception ex) { MessageBox.Show(window, "删除失败：" + ex.Message); }
            };
            var fabric = new Button { Content = "Fabric 官方下载", Margin = new Thickness(0,0,8,0), Padding = new Thickness(12,7,12,7) };
            fabric.Click += (_,__) => Process.Start(new ProcessStartInfo("https://fabricmc.net/use/installer/") { UseShellExecute = true });
            var browse = new Button { Content = "在线搜索 / 下载模组（Modrinth）", Margin = new Thickness(0,0,8,0), Padding = new Thickness(12,7,12,7), Background = System.Windows.Media.Brushes.SteelBlue, Foreground = System.Windows.Media.Brushes.White };
            browse.Click += async (_,__) =>
            {
                var (预设版本, 预设加载器) = GuessTargetFromSelection();
                await OpenModrinthBrowserAsync(modsDir, Refresh, 预设版本, 预设加载器);
            };
            buttons.Children.Add(open); buttons.Children.Add(import); buttons.Children.Add(remove); buttons.Children.Add(forge); buttons.Children.Add(fabric); buttons.Children.Add(browse);
            root.Children.Add(buttons); root.Children.Add(list); window.Content = root; Refresh(); window.ShowDialog();
        }
        catch (Exception ex) { MessageBox.Show("打开模组管理失败：" + ex.Message); }
    }

    private sealed record ModrinthHit(string ProjectId, string Title, string Description, string Slug, string Downloads, string IconUrl);

    /// <summary>从当前选中的版本推断「Minecraft 版本 + 加载器」，给模组下载窗口预填。</summary>
    private (string Mc, string Loader) GuessTargetFromSelection()
    {
        string id = SelectedVersionId();
        if (string.IsNullOrWhiteSpace(id)) return ("", "fabric");
        string loader = "fabric";
        string lower = id.ToLowerInvariant();
        if (lower.Contains("neoforge")) loader = "neoforge";
        else if (lower.Contains("forge")) loader = "forge";
        else if (lower.Contains("quilt")) loader = "quilt";
        else if (lower.Contains("fabric")) loader = "fabric";
        try
        {
            // 加载器版本继承自原版，用根版本号当 Minecraft 版本。
            string root = ResolveRootVersion(id);
            if (!string.IsNullOrWhiteSpace(root)) return (root, loader);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        return (id, loader);
    }

    private async Task OpenModrinthBrowserAsync(string modsDir, Action refreshMods, string defaultMc = "1.20.1", string defaultLoader = "fabric")
    {
        var win = new Window { Title = "X · Modrinth 模组下载中心", Width = 980, Height = 690, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White };
        var root = new DockPanel { Margin = new Thickness(20) };
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "在线模组下载中心", FontSize = 24, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock { Text = "打开即列出热门模组，也可以按关键词搜索。请确保所选 Minecraft 版本和加载器与游戏一致。", Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,5,0,10) });
        var controls = new WrapPanel(); var query = new TextBox { Width = 300, Padding = new Thickness(8), Text = "" }; var mc = new TextBox { Width = 100, Padding = new Thickness(8), Text = string.IsNullOrWhiteSpace(defaultMc) ? "1.20.1" : defaultMc };
        var loader = new ComboBox { Width = 120, Padding = new Thickness(6), ItemsSource = new[] { "fabric", "forge", "neoforge", "quilt" } };
        loader.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { "fabric", "forge", "neoforge", "quilt" }, defaultLoader));
        var search = new Button { Content = "搜索模组", Background = System.Windows.Media.Brushes.SteelBlue, Foreground = System.Windows.Media.Brushes.White };
        controls.Children.Add(new TextBlock { Text = "关键词", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) }); controls.Children.Add(query);
        controls.Children.Add(new TextBlock { Text = "Minecraft", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,4,4,4) }); controls.Children.Add(mc);
        controls.Children.Add(new TextBlock { Text = "加载器", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,4,4,4) }); controls.Children.Add(loader); controls.Children.Add(search);
        top.Children.Add(controls); DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        var results = new ListView { Margin = new Thickness(0,12,0,12) };
        var grid = new GridView();
        // 每个模组显示自己的图标，方便一眼认出是哪个。
        var iconFactory = new FrameworkElementFactory(typeof(Image));
        iconFactory.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding("IconUrl"));
        iconFactory.SetValue(Image.WidthProperty, 30.0);
        iconFactory.SetValue(Image.HeightProperty, 30.0);
        iconFactory.SetValue(Image.StretchProperty, System.Windows.Media.Stretch.Uniform);
        grid.Columns.Add(new GridViewColumn { Header = "图标", Width = 46, CellTemplate = new DataTemplate { VisualTree = iconFactory } });
        grid.Columns.Add(new GridViewColumn { Header = "模组名称", DisplayMemberBinding = new System.Windows.Data.Binding("Title"), Width = 180 });
        grid.Columns.Add(new GridViewColumn { Header = "简介", DisplayMemberBinding = new System.Windows.Data.Binding("Description"), Width = 440 });
        grid.Columns.Add(new GridViewColumn { Header = "下载量", DisplayMemberBinding = new System.Windows.Data.Binding("Downloads"), Width = 100 }); results.View = grid; root.Children.Add(results);
        var bottom = new StackPanel { Orientation = Orientation.Horizontal }; DockPanel.SetDock(bottom, Dock.Bottom);
        var install = new Button { Content = "下载并安装选中模组", Background = System.Windows.Media.Brushes.SeaGreen, Foreground = System.Windows.Media.Brushes.White };
        var openProject = new Button { Content = "打开项目网页" }; var status = new TextBlock { Text = "正在加载模组列表……", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,0,0,0) };
        var progress = new ProgressBar { Width = 170, Height = 14, Margin = new Thickness(8,8,0,0) }; bottom.Children.Add(install); bottom.Children.Add(openProject); bottom.Children.Add(progress); bottom.Children.Add(status); root.Children.Add(bottom);
        List<ModrinthHit> hits = new();
        var sortBox = new ComboBox { Width = 120, Padding = new Thickness(6), ItemsSource = new[] { "按下载量", "按最近更新", "按相关度" }, SelectedIndex = 0 };
        controls.Children.Add(new TextBlock { Text = "排序", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,4,4,4) });
        controls.Children.Add(sortBox);

        // 按当前 Minecraft 版本 + 加载器拼 facets；两者留空就不过滤，直接列全部模组。
        string BuildFacets()
        {
            var parts = new List<string> { "[\"project_type:mod\"]" };
            string mcText = mc.Text.Trim();
            if (mcText.Length > 0) parts.Add($"[\"versions:{mcText}\"]");
            if (loader.SelectedItem is string l && l.Length > 0) parts.Add($"[\"categories:{l}\"]");
            return "[" + string.Join(",", parts) + "]";
        }

        string SortIndex() => sortBox.SelectedIndex switch
        {
            1 => "updated",
            2 => "relevance",
            _ => "downloads"
        };

        async Task RunSearchAsync()
        {
            search.IsEnabled = false; install.IsEnabled = false;
            status.Text = "正在从 Modrinth 加载模组……";
            try
            {
                string url = "https://api.modrinth.com/v2/search?query=" + Uri.EscapeDataString(query.Text.Trim())
                    + "&facets=" + Uri.EscapeDataString(BuildFacets())
                    + "&index=" + SortIndex() + "&limit=50";
                using var doc = JsonDocument.Parse(await FetchStringAsync(url));
                hits = doc.RootElement.GetProperty("hits").EnumerateArray().Select(x => new ModrinthHit(
                    x.GetProperty("project_id").GetString() ?? "",
                    x.GetProperty("title").GetString() ?? "",
                    x.GetProperty("description").GetString() ?? "",
                    x.GetProperty("slug").GetString() ?? "",
                    x.GetProperty("downloads").ToString(),
                    x.TryGetProperty("icon_url", out var icon) ? icon.GetString() ?? "" : "")).ToList();
                results.ItemsSource = null;
                results.ItemsSource = hits;
                status.Text = hits.Count == 0
                    ? "这个条件下一个模组都没有，试着清空关键词或换加载器。"
                    : $"已加载 {hits.Count} 个模组，选中后点「下载并安装」。";
            }
            catch (Exception ex) { status.Text = "加载失败：" + ex.Message; }
            finally { search.IsEnabled = true; install.IsEnabled = true; }
        }

        search.Click += async (_, __) => await RunSearchAsync();
        sortBox.SelectionChanged += async (_, __) => await RunSearchAsync();
        // 打开窗口就先列出热门模组，不用先搜。
        win.Loaded += async (_, __) => await RunSearchAsync();

        openProject.Click += (_,__) => { if (results.SelectedItem is ModrinthHit hit) Process.Start(new ProcessStartInfo("https://modrinth.com/mod/" + Uri.EscapeDataString(hit.Slug)) { UseShellExecute = true }); };
        install.Click += async (_,__) =>
        {
            if (results.SelectedItem is not ModrinthHit hit) { MessageBox.Show(win, "请先选择一个模组。"); return; }
            if (string.IsNullOrWhiteSpace(mc.Text) || loader.SelectedItem is not string loaderName) { MessageBox.Show(win, "请填写 Minecraft 版本并选择加载器。"); return; }
            install.IsEnabled = false; progress.IsIndeterminate = true; status.Text = "正在查找兼容文件……";
            try
            {
                string versionsUrl = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(hit.ProjectId)}/version?game_versions={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { mc.Text.Trim() }))}&loaders={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loaderName }))}";
                using var doc = JsonDocument.Parse(await FetchStringAsync(versionsUrl));
                var version = doc.RootElement.EnumerateArray().FirstOrDefault();
                if (version.ValueKind != JsonValueKind.Object) throw new Exception($"没有找到适用于 Minecraft {mc.Text} + {loaderName} 的发布文件。请确认版本和加载器。 ");
                var file = version.GetProperty("files").EnumerateArray().FirstOrDefault(f => f.TryGetProperty("primary", out var primary) && primary.GetBoolean());
                if (file.ValueKind != JsonValueKind.Object) file = version.GetProperty("files")[0];
                string fileName = Path.GetFileName(file.GetProperty("filename").GetString() ?? "mod.jar"); string downloadUrl = file.GetProperty("url").GetString() ?? throw new Exception("模组文件缺少下载地址。");
                if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) throw new Exception("下载文件不是 JAR 模组，已取消安装。");
                Directory.CreateDirectory(modsDir); string target = Path.Combine(modsDir, fileName);
                if (File.Exists(target) && MessageBox.Show(win, $"{fileName} 已存在。是否覆盖？", "文件已存在", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                await DownloadAndVerifyAsync(downloadUrl, target, file.TryGetProperty("hashes", out var hashes) && hashes.TryGetProperty("sha1", out var sha) ? sha.GetString() : null, file.TryGetProperty("size", out var size) ? size.GetInt64() : null);
                refreshMods(); status.Text = "安装完成：" + fileName;
                Log($"从 Modrinth 安装模组：{hit.Title} / {fileName}（MC {mc.Text}, {loaderName}）");
                MessageBox.Show(win, $"模组已下载到 mods 文件夹：\n{fileName}\n\n如果它依赖其他模组，请按项目页面说明安装依赖。", "安装完成");
            }
            catch (Exception ex) { status.Text = "安装失败：" + ex.Message; MessageBox.Show(win, ex.Message, "模组下载失败"); }
            finally { progress.IsIndeterminate = false; install.IsEnabled = true; }
        };
        win.Content = root; win.ShowDialog();
    }
}
