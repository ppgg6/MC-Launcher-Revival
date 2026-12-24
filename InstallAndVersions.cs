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

    private void ChooseDirectory_Click(object sender, RoutedEventArgs e)
    {
        // .NET 8 起 WPF 自带 OpenFolderDialog，不再需要用 SaveFileDialog 变通。
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Minecraft 游戏目录", Multiselect = false };
        if (Directory.Exists(_gameDir)) dialog.InitialDirectory = _gameDir;
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _gameDir = dialog.FolderName;
            GameDirectoryText.Text = _gameDir;
            SaveSettings();
            Log("游戏目录已切换：" + _gameDir);
        }
    }

    private async void InstallSelected_Click(object sender, RoutedEventArgs e)
    {
        if (VersionsList.SelectedItem is not VersionRow selected)
        {
            SetStatus("请先选择一个版本。");
            return;
        }
        if (_installBusy) { SetStatus("已有安装/下载任务在跑，等它结束或在进度窗口点「取消下载」。"); return; }
        _gameDir = string.IsNullOrWhiteSpace(GameDirectoryText.Text) ? _gameDir : GameDirectoryText.Text.Trim();
        _installBusy = true;
        try
        {
            Directory.CreateDirectory(_gameDir);
            Progress.Value = 0;
            SetStatus($"正在准备安装 {selected.Id}……");
            Log($"开始安装 Vanilla {selected.Id}");
            BeginDownloadSession($"安装 Minecraft {selected.Id}");
            var metaBytes = await FetchBytesAsync(selected.Url);
            using var metaDoc = JsonDocument.Parse(metaBytes);
            var meta = metaDoc.RootElement;
            var versionDir = Path.Combine(_gameDir, "versions", selected.Id);
            Directory.CreateDirectory(versionDir);
            WriteAllBytesAtomic(Path.Combine(versionDir, selected.Id + ".json"), metaBytes);
            Progress.Value = 5;

            await DownloadClientAsync(meta, versionDir, selected.Id);
            Progress.Value = 20;
            await DownloadLibrariesAsync(meta);
            await ExtractNativesAsync(meta);
            await DownloadLoggingAsync(meta);
            Progress.Value = 60;
            await DownloadAssetsAsync(meta);
            Progress.Value = 92;
            if (AutoJavaCheck.IsChecked == true) await EnsureJavaForVersionAsync(meta, selected.Id);
            Progress.Value = 100;
            SetStatus($"版本 {selected.Id} 安装完成。选择正版登录或离线本地账户后即可尝试启动。");
            EndDownloadSession($"安装完成：{selected.Id}");
            Log($"安装流程完成：{selected.Id}。已处理依赖、原生库和 logging 配置。");
            UpdateLaunchAvailability();
        }
        catch (OperationCanceledException)
        {
            SetStatus("安装已取消。");
            Log($"安装已取消：{selected.Id}");
            EndDownloadSession("已取消", ok: false);
        }
        catch (Exception ex)
        {
            SetStatus("安装失败：" + ex.Message);
            Log("安装失败：" + ex);
            EndDownloadSession("安装失败：" + ex.Message, ok: false);
        }
        finally { _installBusy = false; }
    }

    /// <summary>文件存在且大小、SHA-1 都对。</summary>
    private static async Task<bool> FileMatchesAsync(string path, string? sha1, long? size)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            if (size.HasValue && fi.Length != size.Value) return false;
            if (string.IsNullOrWhiteSpace(sha1)) return true;
            return string.Equals(await Sha1Async(path), sha1!.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; }
    }

    /// <summary>完整 SHA-1 校验并修复：客户端 / 依赖库 / 资源索引 / 资源，缺了或坏了就删掉重下。</summary>
    private async void VerifyRepair_Click(object sender, RoutedEventArgs e)
    {
        if (VersionsList.SelectedItem is not VersionRow selected)
        {
            MessageBox.Show("请先在版本列表里选中一个已安装的版本。", "需要选择版本");
            return;
        }
        string id = selected.Id;
        if (!VersionLooksInstalled(id))
        {
            MessageBox.Show("这个版本还没装好（缺少版本 JSON 或原版 jar）。", "无法校验");
            return;
        }
        if (_installBusy) { MessageBox.Show("正在安装或下载中，请等当前任务结束。", "请稍候"); return; }
        if (MessageBox.Show($"对 {id} 做完整 SHA-1 校验：客户端、依赖库、资源索引和资源文件。\n\n缺失或损坏的会重新下载；资源文件很多，可能需要一会儿。继续吗？",
                "校验并修复", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        _installBusy = true;
        try
        {
            BeginDownloadSession($"校验并修复 {id}");
            var meta = MergeVersionChain(id);
            int checkedCount = 0, repaired = 0;

            async Task CheckAsync(string url, string path, string? sha1, long? size, string label)
            {
                _dlStage = "校验：" + label;
                checkedCount++;
                // SHA-1 是 CPU 活，丢到后台线程算，别卡界面。
                if (await Task.Run(() => FileMatchesAsync(path, sha1, size))) return;
                repaired++;
                Log($"校验不通过，重新下载：{path}");
                TryDeleteFile(path);   // 必须删掉：DownloadAndVerifyAsync 对已存在且大小相同的文件会直接跳过
                if (File.Exists(path)) throw new IOException("损坏的文件被占用，删不掉（先关掉游戏再试）：" + path);
                await DownloadAndVerifyAsync(url, path, sha1, size);
            }

            // 1) 客户端 jar（在继承链的根版本目录里）
            string rootId = ResolveRootVersion(id);
            var rootMeta = rootId == id ? meta : MergeVersionChain(rootId);
            if (rootMeta.TryGetProperty("downloads", out var dl) && dl.TryGetProperty("client", out var client))
            {
                string? url = client.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url))
                    await CheckAsync(url!, Path.Combine(_gameDir, "versions", rootId, rootId + ".jar"),
                        client.TryGetProperty("sha1", out var sha) ? sha.GetString() : null,
                        client.TryGetProperty("size", out var sz) ? sz.GetInt64() : null, "client.jar");
            }

            // 2) 依赖库（含老版本 natives classifier）
            if (meta.TryGetProperty("libraries", out var libs))
            {
                foreach (var lib in libs.EnumerateArray())
                {
                    if (!IsAllowed(lib) || !lib.TryGetProperty("downloads", out var d)) continue;
                    if (d.TryGetProperty("artifact", out var art)) await CheckArtifact(art);
                    if (d.TryGetProperty("classifiers", out var cls))
                    {
                        var key = FindNativeClassifier(lib);
                        if (key != null && cls.TryGetProperty(key, out var native)) await CheckArtifact(native);
                    }
                }

                async Task CheckArtifact(JsonElement art)
                {
                    string? path = ResolveLibraryPath(art);
                    string? url = art.TryGetProperty("url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(url)) return;
                    await CheckAsync(url!, path, art.TryGetProperty("sha1", out var sha) ? sha.GetString() : null,
                        art.TryGetProperty("size", out var sz) ? sz.GetInt64() : null, Path.GetFileName(path));
                }
            }

            // 3) 资源索引 + 资源
            if (meta.TryGetProperty("assetIndex", out var ai))
            {
                string indexId = ai.TryGetProperty("id", out var iid) ? iid.GetString() ?? "legacy" : "legacy";
                string? indexUrl = ai.TryGetProperty("url", out var iu) ? iu.GetString() : null;
                string indexPath = Path.Combine(_gameDir, "assets", "indexes", indexId + ".json");
                if (!string.IsNullOrWhiteSpace(indexUrl))
                {
                    await CheckAsync(indexUrl!, indexPath, ai.TryGetProperty("sha1", out var ish) ? ish.GetString() : null,
                        ai.TryGetProperty("size", out var isz) ? isz.GetInt64() : null, "assets index");
                    if (File.Exists(indexPath))
                    {
                        using var indexDoc = JsonDocument.Parse(await File.ReadAllBytesAsync(indexPath));
                        if (indexDoc.RootElement.TryGetProperty("objects", out var objects))
                        {
                            foreach (var obj in objects.EnumerateObject())
                            {
                                if (_skipSounds && (obj.Name.StartsWith("minecraft/sounds/", StringComparison.OrdinalIgnoreCase)
                                                    || obj.Name.StartsWith("sounds/", StringComparison.OrdinalIgnoreCase))) continue;
                                string? hash = obj.Value.TryGetProperty("hash", out var h) ? h.GetString() : null;
                                if (string.IsNullOrWhiteSpace(hash) || hash.Length < 2) continue;
                                string assetPath = Path.Combine(_gameDir, "assets", "objects", hash[..2], hash);
                                string assetUrl = $"https://resources.download.minecraft.net/{hash[..2]}/{hash}";
                                await CheckAsync(assetUrl, assetPath, hash,
                                    obj.Value.TryGetProperty("size", out var osz) ? osz.GetInt64() : null, "asset " + hash[..8]);
                            }
                        }
                    }
                }
            }

            Progress.Value = 100;
            SetStatus($"校验完成：检查 {checkedCount} 个文件，修复 {repaired} 个。");
            Log($"校验完成：{id} 共检查 {checkedCount} 个文件，修复 {repaired} 个。");
            EndDownloadSession($"校验完成：修复 {repaired}/{checkedCount} 个文件");
        }
        catch (OperationCanceledException)
        {
            SetStatus("校验已取消。");
            Log("校验并修复已取消。");
            EndDownloadSession("已取消", ok: false);
        }
        catch (Exception ex)
        {
            SetStatus("校验失败：" + ex.Message);
            Log("校验并修复失败：" + ex);
            EndDownloadSession("校验失败：" + ex.Message, ok: false);
        }
        finally { _installBusy = false; }
    }

    /// <summary>安装游戏后，顺带准备该版本元数据要求的 Java，并把结果绑定到版本上。</summary>
    private async Task EnsureJavaForVersionAsync(JsonElement meta, string version)
    {
        int javaMajor = meta.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var jm)
            ? jm.GetInt32()
            : GuessJavaMajor(version);
        if (_versionJavaPaths.TryGetValue(version, out var bound) && File.Exists(bound) && IsJavaCompatible(bound, javaMajor))
        {
            Log($"版本 {version} 已有可用的 Java {javaMajor}：{bound}");
            return;
        }
        try
        {
            SetStatus($"正在准备 Minecraft {version} 需要的 Java {javaMajor}……");
            string javaPath = await InstallJavaRuntimeAsync(javaMajor);
            _versionJavaPaths[version] = javaPath;
            SaveSettings();
            SetStatus($"Java {javaMajor} 已就绪，并绑定到版本 {version}。");
            Log($"已为版本 {version} 绑定 Java {javaMajor}：{javaPath}");
        }
        catch (OperationCanceledException) { throw; }   // 用户取消安装：让上层按“已取消”处理
        catch (Exception ex)
        {
            // Java 装不上不影响已经下载好的游戏文件，提示用户并继续。
            SetStatus($"游戏已安装，但 Java {javaMajor} 自动安装失败：{ex.Message}");
            Log("Java 自动安装失败（游戏文件已保留）：" + ex);
        }
    }

    /// <summary>判断版本能否启动：自己的 jar，或继承链根版本（原版）的 jar 存在。</summary>
    private void InstanceSettings_Click(object sender, RoutedEventArgs e)
    {
        string id = SelectedVersionId();
        if (string.IsNullOrWhiteSpace(id)) { MessageBox.Show("先选一个版本。", "需要选择版本"); return; }
        _instances.TryGetValue(id, out var current);
        current ??= new InstanceProfile();

        var win = new Window
        {
            Title = "实例设置 · " + id, Width = 480, Height = 380, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "实例设置", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = id, Foreground = Brushes.Gray, Margin = new Thickness(0, 4, 0, 12) });

        panel.Children.Add(new TextBlock { Text = "这个实例的内存（MB）", Foreground = Brushes.Gray, FontSize = 12 });
        var memBox = new ComboBox { ItemsSource = new[] { "1024", "2048", "4096", "6144", "8192", "12288", "16384" }, Margin = new Thickness(0, 4, 0, 12), Padding = new Thickness(6) };
        memBox.SelectedItem = (current.Memory ?? 0) > 0 ? current.Memory.ToString() : "4096";
        panel.Children.Add(memBox);

        panel.Children.Add(new TextBlock { Text = "这个实例专用的 Java（留空用默认）", Foreground = Brushes.Gray, FontSize = 12 });
        var javaBox = new TextBox { Text = current.JavaPath ?? "", Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(javaBox);
        var pick = new Button { Content = "选择 java.exe", HorizontalAlignment = HorizontalAlignment.Left };
        pick.Click += (_, __) =>
        {
            var dlg = new OpenFileDialog { Filter = "java.exe|java.exe|所有文件|*.*" };
            if (dlg.ShowDialog() == true) javaBox.Text = dlg.FileName;
        };
        panel.Children.Add(pick);

        panel.Children.Add(new TextBlock { Text = "备注", Foreground = Brushes.Gray, FontSize = 12, Margin = new Thickness(0, 12, 0, 0) });
        var noteBox = new TextBox { Text = current.Note ?? "", Margin = new Thickness(0, 4, 0, 12) };
        panel.Children.Add(noteBox);

        var save = new Button { Content = "保存", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(20, 8, 20, 8) };
        save.Click += (_, __) =>
        {
            var profile = new InstanceProfile
            {
                Memory = int.TryParse(memBox.SelectedItem?.ToString(), out int mb) ? mb : null,
                JavaPath = string.IsNullOrWhiteSpace(javaBox.Text) ? null : javaBox.Text.Trim(),
                Note = string.IsNullOrWhiteSpace(noteBox.Text) ? null : noteBox.Text.Trim()
            };
            _instances[id] = profile;
            try { SaveSettings(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            Log($"实例设置已保存：{id}（内存 {profile.Memory?.ToString() ?? "默认"}）");
            win.Close();
        };
        panel.Children.Add(save);
        win.Content = panel;
        win.ShowDialog();
    }

    private bool VersionLooksInstalled(string id)
    {
        try
        {
            string dir = Path.Combine(_gameDir, "versions", id);
            if (!File.Exists(Path.Combine(dir, id + ".json"))) return false;
            string root = ResolveRootVersion(id);
            return File.Exists(Path.Combine(_gameDir, "versions", root, root + ".jar"));
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; }
    }

    private async void InstallFabric_Click(object sender, RoutedEventArgs e)
    {
        string mc = (VersionsList.SelectedItem as VersionRow)?.Id ?? "";
        if (string.IsNullOrWhiteSpace(mc))
        {
            MessageBox.Show("请先在版本列表里选中一个 Minecraft 版本，再安装 Fabric。", "需要选择版本");
            return;
        }
        if (MessageBox.Show($"将为 Minecraft {mc} 安装 Fabric 加载器（会自动下载 Fabric 的库文件）。继续吗？",
                "安装 Fabric", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_installBusy) { MessageBox.Show("正在安装或下载中，请等当前任务结束。", "请稍候"); return; }
        _installBusy = true;
        BeginDownloadSession($"安装 Fabric {mc}");
        try { await InstallFabricAsync(mc); EndDownloadSession($"Fabric 安装完成：{mc}"); }
        catch (OperationCanceledException) { SetStatus("Fabric 安装已取消。"); Log("Fabric 安装已取消。"); EndDownloadSession("已取消", ok: false); }
        catch (Exception ex)
        {
            SetStatus("Fabric 安装失败：" + ex.Message);
            Log("Fabric 安装失败：" + ex);
            EndDownloadSession("安装失败：" + ex.Message, ok: false);
            MessageBox.Show(ex.Message, "安装失败");
        }
        finally { _installBusy = false; }
    }

    /// <summary>Fabric / Quilt 共用：拉加载器版本与 profile，落盘版本 JSON 并下载它新增的库。</summary>
    private async Task InstallProfileLoaderAsync(string label, string mcVersion, string metaBase, string fallbackIdPrefix, string modsHint)
    {
        SetStatus($"正在查询 Minecraft {mcVersion} 可用的 {label} 加载器……");
        using var listDoc = JsonDocument.Parse(await FetchBytesAsync($"{metaBase}/versions/loader/{Uri.EscapeDataString(mcVersion)}"));
        if (listDoc.RootElement.ValueKind != JsonValueKind.Array || listDoc.RootElement.GetArrayLength() == 0)
            throw new InvalidDataException($"Minecraft {mcVersion} 没有可用的 {label} 加载器（版本号可能写错，或还没有支持）。");
        string loader = listDoc.RootElement[0].GetProperty("loader").GetProperty("version").GetString()
            ?? throw new InvalidDataException($"{label} 返回的加载器版本为空。");

        SetStatus($"正在获取 {label} {loader} 的版本配置……");
        string profileJson = await FetchStringAsync(
            $"{metaBase}/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loader)}/profile/json");
        using var profDoc = JsonDocument.Parse(profileJson);
        var profile = profDoc.RootElement;

        string id = profile.TryGetProperty("id", out var idEl) && idEl.GetString() is string pid && !string.IsNullOrWhiteSpace(pid)
            ? pid : $"{fallbackIdPrefix}-{loader}-{mcVersion}";
        string versionDir = Path.Combine(_gameDir, "versions", id);
        Directory.CreateDirectory(versionDir);
        WriteAllTextAtomic(Path.Combine(versionDir, id + ".json"), profileJson);
        Log($"已写入 {label} 版本配置：{id}");

        SetStatus($"正在下载 {label} {loader} 的库文件……");
        int count = await DownloadMavenLibrariesAsync(profile);
        Log($"{label} 库文件处理完成：{count} 个。");

        if (AutoJavaCheck.IsChecked == true) await EnsureJavaForVersionAsync(MergeVersionChain(id), id);

        Progress.Value = 100;
        SetStatus($"{label} {loader} 已安装到 Minecraft {mcVersion}，版本名 {id}。");
        if (!_versions.Any(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            _versions.Insert(0, new VersionRow(id, label.ToLowerInvariant(), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ""));
            VersionsList.ItemsSource = null;
            VersionsList.ItemsSource = _versions;
        }
        VersionsList.SelectedItem = _versions.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
        UpdateLaunchAvailability();
        MessageBox.Show($"{label} 安装完成。\n\n版本：{id}\n\n现在可以把 {modsHint} 模组放进 {Path.Combine(_gameDir, "mods")} 再启动。", "安装完成");
    }

    private Task InstallFabricAsync(string mcVersion)
        => InstallProfileLoaderAsync("Fabric", mcVersion, "https://meta.fabricmc.net/v2", "fabric-loader", "Fabric");

    private async void InstallQuilt_Click(object sender, RoutedEventArgs e)
    {
        string mc = (VersionsList.SelectedItem as VersionRow)?.Id ?? "";
        if (string.IsNullOrWhiteSpace(mc))
        {
            MessageBox.Show("请先在版本列表里选中一个 Minecraft 版本，再安装 Quilt。", "需要选择版本");
            return;
        }
        if (MessageBox.Show($"将为 Minecraft {mc} 安装 Quilt 加载器（会自动下载 Quilt 的库文件）。继续吗？",
                "安装 Quilt", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_installBusy) { MessageBox.Show("正在安装或下载中，请等当前任务结束。", "请稍候"); return; }
        _installBusy = true;
        BeginDownloadSession($"安装 Quilt {mc}");
        try { await InstallQuiltAsync(mc); EndDownloadSession($"Quilt 安装完成：{mc}"); }
        catch (OperationCanceledException) { SetStatus("Quilt 安装已取消。"); Log("Quilt 安装已取消。"); EndDownloadSession("已取消", ok: false); }
        catch (Exception ex)
        {
            SetStatus("Quilt 安装失败：" + ex.Message);
            Log("Quilt 安装失败：" + ex);
            EndDownloadSession("安装失败：" + ex.Message, ok: false);
            MessageBox.Show(ex.Message, "安装失败");
        }
        finally { _installBusy = false; }
    }

    /// <summary>安装 Quilt：和 Fabric 同一套 profile 方式，接口换成 meta.quiltmc.org v3。</summary>
    private Task InstallQuiltAsync(string mcVersion)
        => InstallProfileLoaderAsync("Quilt", mcVersion, "https://meta.quiltmc.org/v3", "quilt-loader", "Quilt / Fabric");

    /// <summary>删除选中版本：连它自己的目录（存档/模组/配置）一起删，加载器版本要确认不误删原版。</summary>
    private void DeleteVersion_Click(object sender, RoutedEventArgs e)
    {
        string id = SelectedVersionId();
        if (string.IsNullOrWhiteSpace(id)) { MessageBox.Show("请先在版本列表里选中一个版本。", "需要选择版本"); return; }
        string dir = Path.Combine(_gameDir, "versions", id);
        if (!Directory.Exists(dir)) { MessageBox.Show("这个版本的目录不存在，可能已经被删掉了。", "找不到版本"); return; }

        // 有加载器版本依赖它时，删了会让那些版本起不来。
        var dependents = Directory.Exists(Path.Combine(_gameDir, "versions"))
            ? Directory.GetDirectories(Path.Combine(_gameDir, "versions"))
                .Select(d => Path.GetFileName(d))
                .Where(other => !string.Equals(other, id, StringComparison.OrdinalIgnoreCase))
                .Where(other => { try { return string.Equals(ResolveRootVersion(other), id, StringComparison.OrdinalIgnoreCase) && !string.Equals(other, id, StringComparison.OrdinalIgnoreCase); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; } })
                .ToList()
            : new List<string>();

        string extra = "";
        if (_isolatedVersions.Contains(id)) extra += "\n\n⚠ 这个版本开了隔离：它的存档、模组、配置都在这个目录里，会一起消失。";
        if (dependents.Count > 0) extra += $"\n\n⚠ 这些加载器版本依赖它，删掉后将无法启动：\n{string.Join("\n", dependents.Take(5))}";

        if (MessageBox.Show($"确定删除版本 {id} 吗？\n\n目录：{dir}{extra}", "确认删除",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        try
        {
            Directory.Delete(dir, true);
            _isolatedVersions.Remove(id);
            _versionJavaPaths.Remove(id);
            try { SaveSettings(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            _versions.RemoveAll(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
            VersionsList.ItemsSource = null;
            VersionsList.ItemsSource = _versions;
            SyncIsolationCheck();
            UpdateLaunchAvailability();
            Log($"已删除版本：{id}");
            SetStatus($"已删除版本 {id}。");
        }
        catch (Exception ex)
        {
            MessageBox.Show("删除失败：" + ex.Message + "\n\n如果游戏正在运行，请先退出游戏。", "删除失败");
            Log("删除版本失败：" + ex);
        }
    }

    private async void InstallNeoForge_Click(object sender, RoutedEventArgs e)
    {
        string mc = (VersionsList.SelectedItem as VersionRow)?.Id ?? "";
        if (string.IsNullOrWhiteSpace(mc)) { MessageBox.Show("请先在版本列表里选中一个 Minecraft 版本。", "需要选择版本"); return; }
        if (MessageBox.Show($"将为 Minecraft {mc} 安装 NeoForge（会下载官方安装器并运行，可能需要几分钟）。继续吗？",
                "安装 NeoForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_installBusy) { MessageBox.Show("正在安装或下载中，请等当前任务结束。", "请稍候"); return; }
        _installBusy = true;
        BeginDownloadSession($"安装 NeoForge {mc}");
        try { await InstallNeoForgeAsync(mc); EndDownloadSession($"NeoForge 安装完成：{mc}"); }
        catch (OperationCanceledException) { SetStatus("NeoForge 安装已取消。"); Log("NeoForge 安装已取消。"); EndDownloadSession("已取消", ok: false); }
        catch (Exception ex)
        {
            SetStatus("NeoForge 安装失败：" + ex.Message);
            Log("NeoForge 安装失败：" + ex);
            EndDownloadSession("安装失败：" + ex.Message, ok: false);
            MessageBox.Show(ex.Message, "安装失败");
        }
        finally { _installBusy = false; }
    }

    /// <summary>NeoForge 版本号形如 21.1.77，对应 Minecraft 1.21.1；安装同样走官方 installer。</summary>
    private async Task InstallNeoForgeAsync(string mcVersion)
    {
        SetStatus("正在查询 NeoForge 版本……");
        string xml = await FetchStringAsync("https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml");
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        var all = doc.Descendants("version").Select(v => v.Value.Trim()).Where(v => v.Length > 0).ToList();
        // 1.21 对应 NeoForge 21.0.x，1.21.1 对应 21.1.x，1.21.11 对应 21.11.x；
        // 还要按数字排序：字符串比会把 21.1.9 排在 21.1.77 前面。
        string? prefix = NeoForgePrefixFor(mcVersion);
        var candidates = prefix == null ? new List<string>() : all.Where(v => v.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        string? picked = candidates.Where(v => !v.Contains('-')).OrderByDescending(v => VersionKey(v)).FirstOrDefault()
            ?? candidates.OrderByDescending(v => VersionKey(v)).FirstOrDefault();
        if (picked is null)
            throw new InvalidDataException($"NeoForge 没有匹配 Minecraft {mcVersion} 的版本（它按 21.1.x 对应 1.21.1 这种规则编号）。");

        string fileName = $"neoforge-{picked}-installer.jar";
        string url = $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{picked}/{fileName}";
        string? id = await InstallWithOfficialInstallerAsync("NeoForge", mcVersion, url, fileName, "neoforge");
        if (id == null) return;   // 用户拒绝下载 Java
        SetStatus($"NeoForge {picked} 已安装（版本 {id}）。");
        MessageBox.Show($"NeoForge 安装完成。\n\n版本：{id}", "安装完成");
    }

    /// <summary>
    /// Forge / NeoForge 共用：下载 installer → 用匹配 Java 跑 --installClient → 在 versions 里找到新版本并注册到列表。
    /// 返回 null 表示用户在“缺 Java”提示里选了「否」。
    /// </summary>
    private async Task<string?> InstallWithOfficialInstallerAsync(string label, string mcVersion, string installerUrl, string installerFileName, string versionMarker)
    {
        string installer = Path.Combine(_gameDir, "installers", installerFileName);
        SetStatus($"正在下载 {label} 安装器……");
        await DownloadAndVerifyAsync(installerUrl, installer, null, null);

        int javaMajor = JavaMajorFor(mcVersion);
        string java;
        try { java = FindJava(javaMajor); }
        catch (FileNotFoundException)
        {
            var choice = MessageBox.Show($"运行 {label} 安装器需要 Java {javaMajor}，当前没有找到。现在下载吗？",
                "缺少 Java", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (choice != MessageBoxResult.Yes) return null;
            java = await InstallJavaRuntimeAsync(javaMajor);
        }

        SetStatus($"正在运行 {label} 安装器（这一步可能要好几分钟，请不要关掉启动器）……");
        var psi = new ProcessStartInfo(java)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _gameDir
        };
        psi.ArgumentList.Add("-jar");
        psi.ArgumentList.Add(installer);
        psi.ArgumentList.Add("--installClient");
        psi.ArgumentList.Add(_gameDir);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{label} 安装器没有启动。");
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string output = (await outTask) + "\n" + (await errTask);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{label} 安装器返回 {process.ExitCode}。最后输出：\n{TailText(output, 500)}");
        Log($"{label} 安装器完成，输出片段：" + TailText(output, 160));

        string versionsDir = Path.Combine(_gameDir, "versions");
        string? installed = Directory.Exists(versionsDir)
            ? Directory.GetDirectories(versionsDir)
                .Where(d =>
                {
                    string n = Path.GetFileName(d);
                    if (!n.Contains(versionMarker, StringComparison.OrdinalIgnoreCase)) return false;
                    // Forge 找目录时别把 neoforge 的目录认成 forge。
                    return !(versionMarker.Equals("forge", StringComparison.OrdinalIgnoreCase)
                             && n.Contains("neoforge", StringComparison.OrdinalIgnoreCase));
                })
                .OrderByDescending(Directory.GetLastWriteTime)
                .FirstOrDefault()
            : null;
        if (installed == null) throw new InvalidDataException($"安装器跑完了，但 versions 里没有出现 {label} 版本。");
        string id = Path.GetFileName(installed);
        Log($"{label} 版本已安装：{id}");

        if (!_versions.Any(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            _versions.Insert(0, new VersionRow(id, versionMarker, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ""));
            VersionsList.ItemsSource = null;
            VersionsList.ItemsSource = _versions;
        }
        Progress.Value = 100;
        VersionsList.SelectedItem = _versions.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
        UpdateLaunchAvailability();
        return id;
    }

    private async void ImportModpack_Click(object sender, RoutedEventArgs e)
    {
        string id = SelectedVersionId();
        if (string.IsNullOrWhiteSpace(id)) { MessageBox.Show("先选一个版本：整合包会装进这个版本的游戏目录。", "需要选择版本"); return; }
        var picker = new OpenFileDialog { Title = "选择 Modrinth 整合包", Filter = "Modrinth 整合包 (*.mrpack)|*.mrpack|所有文件 (*.*)|*.*" };
        if (picker.ShowDialog() != true) return;
        string gameDir = GameDirForVersion(id);
        if (MessageBox.Show($"将把整合包导入到：\n{gameDir}\n\n已有的同名文件会被覆盖。继续吗？",
                "导入整合包", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await ImportModpackAsync(picker.FileName, gameDir, id); }
        catch (Exception ex)
        {
            SetStatus("整合包导入失败：" + ex.Message);
            Log("整合包导入失败：" + ex);
            MessageBox.Show(ex.Message, "导入失败");
        }
    }

    /// <summary>导入 .mrpack：读 modrinth.index.json，下载 files、解压 overrides 到游戏目录。</summary>
    private async Task ImportModpackAsync(string mrpack, string gameDir, string versionId)
    {
        string temp = Path.Combine(Path.GetTempPath(), "xlauncher-pack-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        string stage = "";
        try
        {
            SetStatus("正在解压整合包……");
            ExtractZipSafe(mrpack, temp);
            string indexPath = Path.Combine(temp, "modrinth.index.json");
            if (!File.Exists(indexPath)) throw new InvalidDataException("这个包里没有 modrinth.index.json，可能不是 Modrinth 整合包。");

            using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
            string packName = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "" : Path.GetFileName(mrpack);
            if (doc.RootElement.TryGetProperty("dependencies", out var deps))
            {
                string? mc = deps.TryGetProperty("minecraft", out var m) ? m.GetString() : null;
                string loader = deps.EnumerateObject().FirstOrDefault(p => p.Name.Contains("loader", StringComparison.OrdinalIgnoreCase) || p.Name is "forge" or "neoforge").Name;
                string root = ResolveRootVersion(versionId);
                if (!string.IsNullOrWhiteSpace(mc) && !string.Equals(mc, root, StringComparison.OrdinalIgnoreCase)
                    && MessageBox.Show($"这个整合包是给 Minecraft {mc} 的，当前选的版本继承自 {root}。仍要导入吗？", "版本不一致",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            }

            // 第一步：所有下载和 overrides 都先放到临时 stage 目录，不碰游戏目录。
            // stage 放在游戏目录同盘的父目录下，后面 Directory.Move 才不跨盘。
            string gameRootForStage = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string stageParent = Path.GetDirectoryName(gameRootForStage) ?? throw new InvalidOperationException("游戏目录太靠根，无法导入整合包。");
            stage = Path.Combine(stageParent, ".xlauncher-mrpack-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            string stageRoot = Path.GetFullPath(stage);
            string stageRootWithSep = stageRoot.EndsWith(Path.DirectorySeparatorChar) ? stageRoot : stageRoot + Path.DirectorySeparatorChar;

            var files = doc.RootElement.GetProperty("files").EnumerateArray().ToList();
            int done = 0;
            foreach (var f in files)
            {
                string rel = f.GetProperty("path").GetString() ?? "";
                if (string.IsNullOrWhiteSpace(rel)) continue;
                string dest = Path.GetFullPath(Path.Combine(stageRoot, rel));
                // 防止 ../ 跳出临时目录。
                if (!dest.StartsWith(stageRootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    Log($"整合包文件路径越界，已跳过：{rel}");
                    continue;
                }
                var urls = f.TryGetProperty("downloads", out var dl) ? dl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : new List<string>();
                if (urls.Count == 0) continue;
                string? sha1 = f.TryGetProperty("hashes", out var hs) && hs.TryGetProperty("sha1", out var s1) ? s1.GetString() : null;
                long? size = f.TryGetProperty("fileSize", out var fs) ? fs.GetInt64() : null;
                await DownloadAndVerifyAsync(urls[0], dest, sha1, size);
                done++;
                SetStatus($"整合包 {packName}：正在下载 {done}/{files.Count} 个文件（先存临时目录）");
                _ = Dispatcher.BeginInvoke(() => Progress.Value = files.Count == 0 ? 80 : 80.0 * done / files.Count);
            }

            string overrides = Path.Combine(temp, "overrides");
            if (Directory.Exists(overrides)) CopyDirectory(overrides, stage);

            // 第二步：下载/覆盖全部成功后才正式写入游戏目录；逐文件替换，旧文件先改名留底，失败整体回滚。
            string gameRoot = Path.GetFullPath(gameDir);
            string gameRootWithSep = gameRoot.EndsWith(Path.DirectorySeparatorChar) ? gameRoot : gameRoot + Path.DirectorySeparatorChar;
            var backups = new List<(string Target, string Backup)>();
            var placedFiles = new List<string>();
            int applied = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(stage, file);
                    string target = Path.GetFullPath(Path.Combine(gameRoot, rel));
                    if (!target.StartsWith(gameRootWithSep, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("整合包路径越界：" + rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (Directory.Exists(target)) throw new IOException("目标位置已被目录占用：" + target);
                    if (File.Exists(target))
                    {
                        string backup = target + ".xlauncher-old-" + Guid.NewGuid().ToString("N");
                        File.Move(target, backup);
                        backups.Add((target, backup));
                    }
                    File.Move(file, target);
                    placedFiles.Add(target);
                    applied++;
                }
            }
            catch (Exception __ex)
            {
                ErrorLog.Swallowed(__ex);
                foreach (string p in placedFiles) TryDeletePath(p);
                foreach (var (target, backup) in backups)
                {
                    try { if (File.Exists(backup)) File.Move(backup, target); }
                    catch (Exception __ex2) { ErrorLog.Swallowed(__ex2); }
                }
                throw new IOException("导入失败，已回滚（游戏目录恢复原样）：" + __ex.Message, __ex);
            }
            foreach (var (_, backup) in backups) TryDeletePath(backup);

            Progress.Value = 100;
            SetStatus($"整合包「{packName}」已导入：{applied} 个文件。");
            Log($"整合包导入完成：{packName} → {gameDir}（下载 {done} 个，正式写入 {applied} 个）");
            MessageBox.Show($"整合包「{packName}」导入完成。\n\n{files.Count} 个下载项 + overrides 已放进：\n{gameDir}\n\n提示：记得确认加载器版本与整合包要求一致。", "导入完成");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            try { if (stage.Length > 0 && Directory.Exists(stage)) Directory.Delete(stage, true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(source, file);
            string target = Path.Combine(destination, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
}
