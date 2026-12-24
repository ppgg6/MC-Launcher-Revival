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

    private async void InstallForge_Click(object sender, RoutedEventArgs e)
    {
        string mc = (VersionsList.SelectedItem as VersionRow)?.Id ?? "";
        if (string.IsNullOrWhiteSpace(mc))
        {
            MessageBox.Show("请先在版本列表里选中一个 Minecraft 版本，再安装 Forge。", "需要选择版本");
            return;
        }
        if (MessageBox.Show($"将为 Minecraft {mc} 安装 Forge（会下载官方安装器并运行它，可能需要几分钟）。继续吗？",
                "安装 Forge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_installBusy) { MessageBox.Show("正在安装或下载中，请等当前任务结束。", "请稍候"); return; }
        _installBusy = true;
        BeginDownloadSession($"安装 Forge {mc}");
        try { await InstallForgeAsync(mc); EndDownloadSession($"Forge 安装完成：{mc}"); }
        catch (OperationCanceledException) { SetStatus("Forge 安装已取消。"); Log("Forge 安装已取消。"); EndDownloadSession("已取消", ok: false); }
        catch (Exception ex)
        {
            SetStatus("Forge 安装失败：" + ex.Message);
            Log("Forge 安装失败：" + ex);
            EndDownloadSession("安装失败：" + ex.Message, ok: false);
            MessageBox.Show(ex.Message, "安装失败");
        }
        finally { _installBusy = false; }
    }

    /// <summary>用官方安装器装 Forge：查推荐版本 → 下 installer → 用匹配的 Java 跑 --installClient。</summary>
    private async Task InstallForgeAsync(string mcVersion)
    {
        SetStatus($"正在查询 Forge {mcVersion} 的可用版本……");
        string promotions = await FetchStringAsync("https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json");
        using var promosDoc = JsonDocument.Parse(promotions);
        string? forgeVer = null;
        if (promosDoc.RootElement.TryGetProperty("promos", out var promos))
        {
            if (promos.TryGetProperty(mcVersion + "-recommended", out var rec)) forgeVer = rec.GetString();
            else if (promos.TryGetProperty(mcVersion + "-latest", out var lat)) forgeVer = lat.GetString();
        }
        if (string.IsNullOrWhiteSpace(forgeVer))
            throw new InvalidDataException($"Forge 没有支持 Minecraft {mcVersion} 的版本（到官网确认该版本是否已被支持）。");

        string fileName = $"forge-{mcVersion}-{forgeVer}-installer.jar";
        string url = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{mcVersion}-{forgeVer}/{fileName}";
        string? id = await InstallWithOfficialInstallerAsync("Forge", mcVersion, url, fileName, "forge");
        if (id == null) return;
        SetStatus($"Forge {forgeVer} 已安装（版本 {id}）。");
        MessageBox.Show($"Forge 安装完成。\n\n版本：{id}\n\n模组请放进对应版本的 mods 目录。", "安装完成");
    }

    private static string TailText(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[^max..]);

    /// <summary>下载只有 Maven 坐标（name + url）的库，例如 Fabric 提供的那些。</summary>
    private async Task<int> DownloadMavenLibrariesAsync(JsonElement profile)
    {
        if (!profile.TryGetProperty("libraries", out var libs)) return 0;
        var jobs = new List<Task>();
        foreach (var lib in libs.EnumerateArray())
        {
            string? name = lib.TryGetProperty("name", out var n) ? n.GetString() : null;
            string? baseUrl = lib.TryGetProperty("url", out var u) ? u.GetString() : null;
            string? rel = string.IsNullOrWhiteSpace(name) ? null : MavenRelativePath(name!);
            if (string.IsNullOrWhiteSpace(baseUrl) || rel is null) continue;
            string dest = Path.Combine(_gameDir, "libraries", rel.Replace('/', Path.DirectorySeparatorChar));
            jobs.Add(DownloadAndVerifyAsync(baseUrl!.TrimEnd('/') + "/" + rel, dest, null, null));
        }
        await Task.WhenAll(jobs);
        return jobs.Count;
    }

    /// <summary>元数据没有 javaVersion 时，按版本号猜一个主版本。</summary>
    private static int GuessJavaMajor(string version)
    {
        // 2026 起 Mojang 改用年份版本号（26.1、26.4.1 …），对应 Java 25。
        if (Version.TryParse(version.Split('-', '+')[0], out var parsed) && parsed.Major >= 26) return 25;
        if (version.StartsWith("1.20.5", StringComparison.OrdinalIgnoreCase) || version.StartsWith("1.20.6", StringComparison.OrdinalIgnoreCase)
            || version.StartsWith("1.21", StringComparison.OrdinalIgnoreCase)) return 21;
        if (version.StartsWith("1.18", StringComparison.OrdinalIgnoreCase) || version.StartsWith("1.19", StringComparison.OrdinalIgnoreCase) || version.StartsWith("1.20", StringComparison.OrdinalIgnoreCase)) return 17;
        return 8;
    }

    /// <summary>能读本地版本 JSON（含继承合并）就用里面的 javaVersion，读不到再按版本号猜。</summary>
    private int JavaMajorFor(string versionId)
    {
        try
        {
            var meta = MergeVersionChain(versionId);
            if (meta.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var jm)) return jm.GetInt32();
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        return GuessJavaMajor(versionId);
    }

    /// <summary>NeoForge 版本号规则：Minecraft 1.21 → 21.0.x，1.21.1 → 21.1.x，1.21.11 → 21.11.x。</summary>
    private static string? NeoForgePrefixFor(string mcVersion)
    {
        var m = System.Text.RegularExpressions.Regex.Match(mcVersion, @"^1\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        string minor = m.Groups[1].Value;
        string patch = m.Groups[2].Success ? m.Groups[2].Value : "0";
        return minor + "." + patch + ".";
    }

    /// <summary>把 21.1.77 这类版本号变成可按数字比较的 Version（字符串比会把 .9 排到 .77 前面）。</summary>
    private static Version VersionKey(string text)
        => Version.TryParse(text.Split('-', '+')[0], out var v) ? v : new Version(0, 0);

    private async Task DownloadClientAsync(JsonElement meta, string versionDir, string id)
    {
        if (!meta.TryGetProperty("downloads", out var downloads) || !downloads.TryGetProperty("client", out var client))
            throw new InvalidDataException("版本元数据中没有 client 下载项。");
        var url = client.GetProperty("url").GetString() ?? throw new InvalidDataException("客户端 URL 缺失。");
        var path = Path.Combine(versionDir, id + ".jar");
        await DownloadAndVerifyAsync(url, path,
            client.TryGetProperty("sha1", out var sha) ? sha.GetString() : null,
            client.TryGetProperty("size", out var size) ? size.GetInt64() : null);
        Log("客户端 JAR 下载并校验完成。");
    }

    private async Task DownloadLibrariesAsync(JsonElement meta)
    {
        if (!meta.TryGetProperty("libraries", out var libs)) return;
        var list = libs.EnumerateArray().ToList();
        var jobs = new List<Task>();
        foreach (var lib in list)
        {
            if (!IsAllowed(lib) || !lib.TryGetProperty("downloads", out var downloads)) continue;
            if (downloads.TryGetProperty("artifact", out var artifact)) AddArtifactJob(artifact);
            if (downloads.TryGetProperty("classifiers", out var classifiers))
            {
                var nativeKey = FindNativeClassifier(lib);
                if (nativeKey != null && classifiers.TryGetProperty(nativeKey, out var native)) AddArtifactJob(native);
            }
        }
        await Task.WhenAll(jobs);
        Log($"依赖库并发处理完成：{jobs.Count} 个文件任务。");
        void AddArtifactJob(JsonElement artifact)
        {
            var path = ResolveLibraryPath(artifact);
            var url = artifact.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(url)) return;
            jobs.Add(DownloadAndVerifyAsync(url!, path!, artifact.TryGetProperty("sha1", out var sh) ? sh.GetString() : null,
                artifact.TryGetProperty("size", out var sz) ? sz.GetInt64() : null));
        }
    }

    private bool IsAllowed(JsonElement lib)
    {
        if (!lib.TryGetProperty("rules", out var rules)) return true;
        bool allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            bool match = true;
            if (rule.TryGetProperty("os", out var os))
            {
                if (os.TryGetProperty("name", out var name) && name.GetString() != "windows") match = false;
                if (os.TryGetProperty("arch", out var arch) && arch.GetString() is string a &&
                    !(Environment.Is64BitProcess ? (a == "x86_64" || a == "amd64" || a == "x64") : (a == "x86" || a == "i386"))) match = false;
                if (os.TryGetProperty("version", out var ver) && ver.GetString() is string pattern &&
                    !System.Text.RegularExpressions.Regex.IsMatch(Environment.OSVersion.Version.ToString(), pattern)) match = false;
            }
            if (rule.TryGetProperty("features", out var features) && features.EnumerateObject().Any()) match = false;
            if (match) allowed = rule.TryGetProperty("action", out var action) && action.GetString() == "allow";
        }
        return allowed;
    }

    private string? FindNativeClassifier(JsonElement lib)
    {
        if (!lib.TryGetProperty("natives", out var natives) || !natives.TryGetProperty("windows", out var win)) return null;
        var key = win.GetString()?.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32");
        return key;
    }

    private async Task DownloadAssetsAsync(JsonElement meta)
    {
        if (!meta.TryGetProperty("assetIndex", out var index)) return;
        var id = index.GetProperty("id").GetString() ?? "legacy";
        var url = index.GetProperty("url").GetString();
        if (string.IsNullOrWhiteSpace(url)) return;
        var indexPath = Path.Combine(_gameDir, "assets", "indexes", id + ".json");
        await DownloadAndVerifyAsync(url!, indexPath, index.TryGetProperty("sha1", out var sha) ? sha.GetString() : null,
            index.TryGetProperty("size", out var size) ? size.GetInt64() : null);
        using var indexDoc = JsonDocument.Parse(await File.ReadAllBytesAsync(indexPath));
        if (!indexDoc.RootElement.TryGetProperty("objects", out var objects)) return;
        var entries = objects.EnumerateObject().ToList();
        if (_skipSounds)
        {
            int before = entries.Count;
            entries = entries.Where(o => !(o.Name.StartsWith("minecraft/sounds/", StringComparison.OrdinalIgnoreCase)
                                           || o.Name.StartsWith("sounds/", StringComparison.OrdinalIgnoreCase))).ToList();
            Log($"精简模式：跳过音效资源 {before - entries.Count} 个。");
        }
        int done = 0;
        // 小文件走 AssetSlots（6~16 路），不要被大文件的 MaxParallel（2~8）限制住；取消令牌让“取消下载”能立刻停。
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(DownloadToken);
        await Parallel.ForEachAsync(entries, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 6, 16), CancellationToken = linked.Token }, async (obj, ct) =>
        {
            var hash = obj.Value.GetProperty("hash").GetString();
            if (!string.IsNullOrWhiteSpace(hash) && hash.Length >= 2)
            {
                var assetPath = Path.Combine(_gameDir, "assets", "objects", hash[..2], hash);
                var assetUrl = $"https://resources.download.minecraft.net/{hash[..2]}/{hash}";
                await DownloadAndVerifyAsync(assetUrl, assetPath, hash,
                    obj.Value.TryGetProperty("size", out var sz) ? sz.GetInt64() : null);
            }
            int current = Interlocked.Increment(ref done);
            if (current % 50 == 0 || current == entries.Count)
            {
                _ = Dispatcher.BeginInvoke(() => Progress.Value = 60 + 39.0 * current / Math.Max(1, entries.Count));
                Log($"资源并发下载进度：{current}/{entries.Count}");
            }
        });
        Log($"资源文件并发处理完成：{done}/{entries.Count}。");
    }

    private static async Task<string> Sha1Async(string path)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(fs)).ToLowerInvariant();
    }

    private string? ResolveLibraryPath(JsonElement artifact)
    {
        if (artifact.TryGetProperty("path", out var p))
            return Path.Combine(_gameDir, "libraries", p.GetString()!.Replace('/', Path.DirectorySeparatorChar));
        return null;
    }

    /// <summary>把 Maven 坐标（group:artifact:version[:classifier]）转成库目录里的相对路径。</summary>
    private static string? MavenRelativePath(string name)
    {
        var parts = name.Split(':');
        if (parts.Length < 3 || parts.Any(string.IsNullOrWhiteSpace)) return null;
        string group = parts[0].Replace('.', '/'), artifact = parts[1], version = parts[2];
        string classifier = parts.Length > 3 && !string.IsNullOrWhiteSpace(parts[3]) ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }

    /// <summary>读取指定版本的 JSON（不存在则抛）。</summary>
    private JsonElement LoadVersionJson(string id)
    {
        string path = Path.Combine(_gameDir, "versions", id, id + ".json");
        if (!File.Exists(path)) throw new FileNotFoundException($"找不到版本 JSON：{path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    /// <summary>沿 inheritsFrom 找到最底层的原版版本 id（无继承则返回自身）。</summary>
    private string ResolveRootVersion(string id, int depth = 0)
    {
        if (depth > 6) return id;
        var self = LoadVersionJson(id);
        if (self.TryGetProperty("inheritsFrom", out var parent) && parent.GetString() is string parentId && !string.IsNullOrWhiteSpace(parentId))
            return ResolveRootVersion(parentId, depth + 1);
        return id;
    }

    /// <summary>把加载器版本的增量 JSON 合并成完整版本（父在前、子覆盖；库和参数按序拼接）。</summary>
    private JsonElement MergeVersionChain(string id, int depth = 0)
    {
        if (depth > 6) throw new InvalidDataException("版本继承层数过深，疑似 inheritsFrom 循环。");
        var self = LoadVersionJson(id);
        if (!self.TryGetProperty("inheritsFrom", out var parentEl) || parentEl.GetString() is not string parentId || string.IsNullOrWhiteSpace(parentId))
            return self;
        var parent = MergeVersionChain(parentId, depth + 1);

        var merged = new System.Text.Json.Nodes.JsonObject();
        foreach (var prop in parent.EnumerateObject())
            merged[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());

        foreach (var prop in self.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "inheritsFrom":
                    break;
                case "libraries":
                    merged["libraries"] = ConcatLibraries(parent, self);
                    break;
                case "arguments":
                    merged["arguments"] = MergeArguments(parent, self);
                    break;
                case "minecraftArguments":
                    {
                        string a = parent.TryGetProperty("minecraftArguments", out var pa) ? pa.GetString() ?? "" : "";
                        string b = prop.Value.GetString() ?? "";
                        merged["minecraftArguments"] = (a + " " + b).Trim();
                        break;
                    }
                default:
                    merged[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
                    break;
            }
        }
        merged["id"] = id;
        return JsonDocument.Parse(merged.ToJsonString()).RootElement;
    }

    private static System.Text.Json.Nodes.JsonArray ConcatLibraries(JsonElement parent, JsonElement child)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var array = new System.Text.Json.Nodes.JsonArray();
        foreach (var source in new[] { parent, child })
        {
            if (!source.TryGetProperty("libraries", out var libs)) continue;
            foreach (var lib in libs.EnumerateArray())
            {
                string key = lib.TryGetProperty("name", out var n) ? n.GetString() ?? "" : Guid.NewGuid().ToString();
                if (!seen.Add(key)) continue;
                array.Add(System.Text.Json.Nodes.JsonNode.Parse(lib.GetRawText()));
            }
        }
        return array;
    }

    private static System.Text.Json.Nodes.JsonObject MergeArguments(JsonElement parent, JsonElement child)
    {
        var result = new System.Text.Json.Nodes.JsonObject();
        foreach (string kind in new[] { "game", "jvm" })
        {
            var list = new System.Text.Json.Nodes.JsonArray();
            foreach (var source in new[] { parent, child })
            {
                if (!source.TryGetProperty("arguments", out var args) || !args.TryGetProperty(kind, out var arr)) continue;
                foreach (var item in arr.EnumerateArray())
                    list.Add(System.Text.Json.Nodes.JsonNode.Parse(item.GetRawText()));
            }
            result[kind] = list;
        }
        return result;
    }

    private Task ExtractNativesAsync(JsonElement meta) => Task.Run(() =>
    {
        string nativesDir = Path.Combine(_gameDir, "versions", meta.TryGetProperty("id", out var idEl) ? idEl.GetString()! : "unknown", "natives");
        Directory.CreateDirectory(nativesDir);
        if (!meta.TryGetProperty("libraries", out var libs)) return;
        foreach (var lib in libs.EnumerateArray())
        {
            if (!IsAllowed(lib) || !lib.TryGetProperty("downloads", out var downloads) || !downloads.TryGetProperty("classifiers", out var classifiers)) continue;
            string? key = FindNativeClassifier(lib);
            if (key == null || !classifiers.TryGetProperty(key, out var native)) continue;
            string? jarPath = ResolveLibraryPath(native);
            if (jarPath == null || !File.Exists(jarPath)) continue;
            string[] excludes = Array.Empty<string>();
            if (lib.TryGetProperty("extract", out var extract) && extract.TryGetProperty("exclude", out var ex)) excludes = ex.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            using var archive = ZipFile.OpenRead(jarPath);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) || excludes.Any(x => entry.FullName.StartsWith(x, StringComparison.OrdinalIgnoreCase))) continue;
                string destination = Path.GetFullPath(Path.Combine(nativesDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(Path.GetFullPath(nativesDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, true);
            }
        }
        Log("Windows 原生库解压完成。");
    });

    private async Task DownloadLoggingAsync(JsonElement meta)
    {
        if (!meta.TryGetProperty("logging", out var logging) || !logging.TryGetProperty("client", out var client) || !client.TryGetProperty("file", out var file)) return;
        string id = meta.GetProperty("id").GetString()!;
        string? url = file.GetProperty("url").GetString();
        if (string.IsNullOrWhiteSpace(url)) return;
        string path = Path.Combine(_gameDir, "assets", "log_configs", file.GetProperty("id").GetString() ?? "client-logging.xml");
        await DownloadAndVerifyAsync(url, path, file.TryGetProperty("sha1", out var sha) ? sha.GetString() : null, file.TryGetProperty("size", out var size) ? size.GetInt64() : null);
        Log("Logging 配置下载完成。");
    }
}
