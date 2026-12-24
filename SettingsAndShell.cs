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

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window { Title = "X 启动器设置", Width = 620, Height = 560, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White };
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "启动器设置", FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,16) });
        TextBox AddField(string label, string value) { panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,8,0,4), Foreground = System.Windows.Media.Brushes.DimGray }); var box = new TextBox { Text = value, Padding = new Thickness(8) }; panel.Children.Add(box); return box; }
        var dir = AddField("Minecraft 游戏目录", _gameDir);
        var java = AddField("Java 可执行文件路径（留空则自动查找）", _javaPath ?? "");
        var oauth = AddField("Microsoft OAuth Client ID", OAuthClientIdText.Text);
        panel.Children.Add(new TextBlock { Text = "默认启动内存", Margin = new Thickness(0,10,0,4), Foreground = System.Windows.Media.Brushes.DimGray });
        var memory = new ComboBox { Padding = new Thickness(6), ItemsSource = new[] { "1024", "2048", "4096", "6144", "8192", "12288", "16384" }, SelectedItem = GetMemory().ToString() }; panel.Children.Add(memory);
        var auto = new CheckBox { Content = "启动器启动时自动检查已安装版本", IsChecked = _autoCheckInstalled, Margin = new Thickness(0,14,0,6) }; panel.Children.Add(auto);
        var proxy = AddField("代理地址（http:// 或 socks5://，留空 = 系统代理）", _proxyUrl ?? "");
        var preferOfficial = new CheckBox { Content = "下载优先使用官方源（默认镜像优先）", IsChecked = DlSources.PreferOfficial, Margin = new Thickness(0,10,0,6) }; panel.Children.Add(preferOfficial);
        var skipSoundsBox = new CheckBox { Content = "精简安装：跳过音效（assets 里最大头，省流量）", IsChecked = _skipSounds, Margin = new Thickness(0,6,0,6) }; panel.Children.Add(skipSoundsBox);
        var note = new TextBlock { Text = "提示：修改游戏目录后，下载和启动页面都会使用新目录。Java 路径需指向 java.exe。", TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,8,0,12) }; panel.Children.Add(note);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right }; var save = new Button { Content = "保存设置", Padding = new Thickness(18,9,18,9), Background = System.Windows.Media.Brushes.SteelBlue, Foreground = System.Windows.Media.Brushes.White }; var cancel = new Button { Content = "取消", Padding = new Thickness(18,9,18,9) }; buttons.Children.Add(save); buttons.Children.Add(cancel); panel.Children.Add(buttons);
        save.Click += (_,__) => { try { _autoCheckInstalled = auto.IsChecked == true; _gameDir = dir.Text.Trim(); GameDirectoryText.Text = _gameDir; _javaPath = string.IsNullOrWhiteSpace(java.Text) ? null : java.Text.Trim(); OAuthClientIdText.Text = oauth.Text.Trim(); if (memory.SelectedItem is string m) MemoryCombo.SelectedIndex = MemoryIndex(m); DlSources.PreferOfficial = preferOfficial.IsChecked == true; _skipSounds = skipSoundsBox.IsChecked == true; ApplyProxySetting(proxy.Text.Trim()); Directory.CreateDirectory(_gameDir); SaveSettings(); SetStatus("设置已保存"); win.Close(); } catch(Exception ex) { MessageBox.Show("保存失败：" + ex.Message); } };
        cancel.Click += (_,__) => win.Close(); win.Content = new ScrollViewer { Content = panel }; win.ShowDialog();
    }

    /// <summary>某个版本实际的游戏目录：隔离版本用 versions/&lt;id&gt;，否则用全局目录。</summary>
    private string GameDirForVersion(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_isolatedVersions.Contains(id)) return _gameDir;
        string dir = Path.Combine(_gameDir, "versions", id);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string SelectedVersionId() => (VersionsList.SelectedItem as VersionRow)?.Id ?? "";

    private bool _syncingIsolation;

    /// <summary>把「版本隔离」勾选框同步成当前选中版本的状态。</summary>
    private void SyncIsolationCheck()
    {
        string id = SelectedVersionId();
        _syncingIsolation = true;
        try
        {
            IsolatedCheck.IsEnabled = !string.IsNullOrWhiteSpace(id);
            IsolatedCheck.IsChecked = !string.IsNullOrWhiteSpace(id) && _isolatedVersions.Contains(id);
        }
        finally { _syncingIsolation = false; }
    }

    private void SetIsolation(bool on)
    {
        if (_syncingIsolation) return;
        string id = SelectedVersionId();
        if (string.IsNullOrWhiteSpace(id)) return;
        if (on) _isolatedVersions.Add(id); else _isolatedVersions.Remove(id);
        try { SaveSettings(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        Log(on ? $"已开启版本隔离：{id}（存档与模组放在 versions/{id}/）" : $"已关闭版本隔离：{id}（回到全局游戏目录）");
    }

    /// <summary>先写临时文件再改名替换：写到一半崩溃/断电也不会把原配置留成半截。</summary>
    private static void WriteAllTextAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    /// <summary>二进制版的原子写入（账号凭据、servers.dat 这类）。</summary>
    private static void WriteAllBytesAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    private string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XLauncher", "settings.json");
    private void LoadSavedSettings() { try { if (!File.Exists(SettingsPath)) return; using var d = JsonDocument.Parse(File.ReadAllText(SettingsPath)); var r=d.RootElement; if(r.TryGetProperty("gameDir",out var gd)&&Directory.Exists(gd.GetString())) { _gameDir=gd.GetString()!; GameDirectoryText.Text=_gameDir; } if(r.TryGetProperty("javaPath",out var jp)) _javaPath=jp.GetString(); if(r.TryGetProperty("oauthClientId",out var oc)) OAuthClientIdText.Text=oc.GetString()??""; if(r.TryGetProperty("autoCheckInstalled",out var ac)) _autoCheckInstalled=ac.ValueKind==JsonValueKind.True; if(r.TryGetProperty("autoJavaOnInstall",out var aj)) AutoJavaCheck.IsChecked=aj.ValueKind==JsonValueKind.True; if(r.TryGetProperty("instances",out var insts)&&insts.ValueKind==JsonValueKind.Object) _instances=JsonSerializer.Deserialize<Dictionary<string,InstanceProfile>>(insts.GetRawText())??new(); if(r.TryGetProperty("isolatedVersions",out var iv)&&iv.ValueKind==JsonValueKind.Array) { _isolatedVersions.Clear(); foreach(var e in iv.EnumerateArray()) if(e.GetString() is string sid) _isolatedVersions.Add(sid); } if(r.TryGetProperty("memory",out var mm)&&int.TryParse(mm.GetString(),out var mem)) MemoryCombo.SelectedIndex=MemoryIndex(mem.ToString()); if(r.TryGetProperty("versionJavaPaths",out var mappings)&&mappings.ValueKind==JsonValueKind.Object) _versionJavaPaths=mappings.EnumerateObject().Where(x=>x.Value.ValueKind==JsonValueKind.String).ToDictionary(x=>x.Name,x=>x.Value.GetString()!,StringComparer.OrdinalIgnoreCase); } catch(Exception ex) { Log("读取设置失败："+ex.Message); } }
    private void SaveSettings() { WriteAllTextAtomic(SettingsPath, JsonSerializer.Serialize(new { gameDir=_gameDir, javaPath=_javaPath, oauthClientId=OAuthClientIdText.Text, memory=GetMemory().ToString(), autoCheckInstalled=_autoCheckInstalled, autoJavaOnInstall=AutoJavaCheck.IsChecked==true, isolatedVersions=_isolatedVersions.ToArray(), instances=_instances, versionJavaPaths=_versionJavaPaths, proxy=_proxyUrl, preferOfficial=DlSources.PreferOfficial, skipSounds=_skipSounds }, new JsonSerializerOptions { WriteIndented=true })); }

    private void DownloadPage_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window { Title = "X · 下载游戏", Width = 900, Height = 650, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White };
        var root = new DockPanel { Margin = new Thickness(20) }; var head = new StackPanel(); head.Children.Add(new TextBlock { Text="下载游戏版本", FontSize=24, FontWeight=FontWeights.SemiBold }); head.Children.Add(new TextBlock { Text="在这里选择要下载的 Minecraft 版本；下载完成后会出现在‘启动游戏’页面。", Foreground=System.Windows.Media.Brushes.Gray, Margin=new Thickness(0,5,0,12) }); DockPanel.SetDock(head,Dock.Top); root.Children.Add(head);
        var list = new ListView(); list.DisplayMemberPath = "Id"; root.Children.Add(list);
        // 下载页只显示官方版本：加载器版本（fabric/forge/neoforge）属于已安装版本，不在这里出现。
        var officialVersions = _versions.Where(v => v.Type is "release" or "snapshot" or "old_beta" or "old_alpha").ToList();
        list.ItemsSource = officialVersions;
        var bottom = new StackPanel { Orientation=Orientation.Horizontal, Margin=new Thickness(0,12,0,0) }; DockPanel.SetDock(bottom,Dock.Bottom); var refresh = new Button { Content="刷新官方版本列表" }; var install = new Button { Content="下载 / 安装选中版本", Background=System.Windows.Media.Brushes.SteelBlue, Foreground=System.Windows.Media.Brushes.White }; var progress = new ProgressBar { Width=220, Height=14, Margin=new Thickness(12,8,0,0), IsIndeterminate=false }; bottom.Children.Add(refresh); bottom.Children.Add(install); bottom.Children.Add(progress); root.Children.Add(bottom);
        refresh.Click += async (_,__) => { await LoadVersionsAsync(); list.ItemsSource=_versions; }; install.Click += async (_,__) => { if(list.SelectedItem is not VersionRow row) { MessageBox.Show("请先选择版本。"); return; } VersionsList.SelectedItem = _versions.FirstOrDefault(x=>x.Id==row.Id); if(VersionsList.SelectedItem==null) { MessageBox.Show("版本清单尚未加载，请先刷新。"); return; } win.Activate(); InstallSelected_Click(this, new RoutedEventArgs()); progress.Value=Progress.Value; };
        win.Content=root; win.Loaded += async (_,__) => { if(_versions.Count==0) { await LoadVersionsAsync(); list.ItemsSource=_versions; } }; win.ShowDialog();
    }

    private void LaunchPage_Click(object sender, RoutedEventArgs e)
    {
        try { _gameDir=string.IsNullOrWhiteSpace(GameDirectoryText.Text)?_gameDir:GameDirectoryText.Text.Trim(); var versionsDir=Path.Combine(_gameDir,"versions"); Directory.CreateDirectory(versionsDir); var installed=Directory.GetDirectories(versionsDir).Select(Path.GetFileName).Where(id=>!string.IsNullOrWhiteSpace(id)).Where(id=>File.Exists(Path.Combine(versionsDir,id!,id+".json")) && File.Exists(Path.Combine(versionsDir,id!,id+".jar"))).ToList(); var win=new Window { Title="X · 启动游戏", Width=700, Height=500, Owner=this, WindowStartupLocation=WindowStartupLocation.CenterOwner, Background=System.Windows.Media.Brushes.White }; var panel=new StackPanel { Margin=new Thickness(22) }; panel.Children.Add(new TextBlock { Text="启动游戏", FontSize=25, FontWeight=FontWeights.SemiBold }); panel.Children.Add(new TextBlock { Text="这里只显示已经安装完成的版本，不会混入尚未下载的版本。", Foreground=System.Windows.Media.Brushes.Gray, Margin=new Thickness(0,5,0,14) }); var list=new ListBox { Height=260, ItemsSource=installed }; panel.Children.Add(list); var go=new Button { Content="启动选中版本", Padding=new Thickness(18,10,18,10), Background=System.Windows.Media.Brushes.SteelBlue, Foreground=System.Windows.Media.Brushes.White, HorizontalAlignment=HorizontalAlignment.Left }; panel.Children.Add(go); go.Click += (_,__) => { if(list.SelectedItem is not string id) { MessageBox.Show("请先选择已安装版本。"); return; } var row=_versions.FirstOrDefault(v=>v.Id==id) ?? new VersionRow(id,"local","本地安装",""); if(!_versions.Any(v=>v.Id==id)) _versions.Add(row); VersionsList.SelectedItem=row; Launch_Click(this,new RoutedEventArgs()); }; win.Content=panel; win.ShowDialog(); } catch(Exception ex) { MessageBox.Show("读取已安装版本失败："+ex.Message); }
    }



    private void OpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(GameDirectoryText.Text);
            Process.Start(new ProcessStartInfo(GameDirectoryText.Text) { UseShellExecute = true });
        }
        catch (Exception ex) { SetStatus("无法打开目录：" + ex.Message); }
    }

    // 自定义标题栏（无边框窗口）的三个按钮。
    private void TitleBar_Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void TitleBar_Maximize_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void TitleBar_Close_Click(object sender, RoutedEventArgs e) => Close();

    private sealed record VersionRow(string Id, string Type, string ReleaseTime, string Url);
}
