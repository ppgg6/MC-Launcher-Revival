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

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_accessToken == null || _uuid == null || _username == null) { MessageBox.Show("请先选择微软正版登录或离线本地账户。", "需要选择账户"); return; }
        if (VersionsList.SelectedItem is not VersionRow selected) { SetStatus("请先选择版本。"); return; }
        try
        {
            string versionDir = Path.Combine(_gameDir, "versions", selected.Id), jsonPath = Path.Combine(versionDir, selected.Id + ".json");
            if (!File.Exists(jsonPath)) throw new FileNotFoundException("所选版本尚未安装，请先安装。");
            // 实例时光机：开游戏前给存档 / 配置 / 模组拍快照（20 分钟内不重复）。
            try
            {
                if (await CreateSnapshotAsync(selected.Id, true)) Log($"已创建时光机快照：{selected.Id}");
            }
            catch (Exception ex) { Log("时光机快照失败：" + ex.Message); }
            // 加载器版本（Fabric/Forge）只有增量 JSON，需要沿 inheritsFrom 合并回原版。
            var meta = MergeVersionChain(selected.Id);
            string rootId = ResolveRootVersion(selected.Id);
            string jarPath = Path.Combine(_gameDir, "versions", rootId, rootId + ".jar");
            if (!File.Exists(jarPath)) throw new FileNotFoundException($"缺少原版客户端 {rootId}.jar，请先安装这个原版版本。");
            int javaMajor = meta.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var jm) ? jm.GetInt32() : GuessJavaMajor(selected.Id);
            _instances.TryGetValue(selected.Id, out var inst);
            string java;
            try
            {
                if (inst?.JavaPath is string instJava && File.Exists(instJava))
                {
                    if (!IsJavaCompatible(instJava, javaMajor))
                        throw new FileNotFoundException($"实例设置的 Java 与要求的主版本不符（需要 Java {javaMajor}）：{instJava}");
                    java = instJava;
                }
                else if (_versionJavaPaths.TryGetValue(selected.Id, out var assigned) && !string.IsNullOrWhiteSpace(assigned))
                {
                    if (!File.Exists(assigned) || !IsJavaCompatible(assigned, javaMajor))
                        throw new FileNotFoundException($"版本 {selected.Id} 指定的 Java 不存在或版本不兼容（需要 Java {javaMajor}+）：{assigned}");
                    java = assigned;
                }
                else java = FindJava(javaMajor);
            }
            catch (FileNotFoundException)
            {
                var choice = MessageBox.Show($"Minecraft {selected.Id} 需要 Java {javaMajor}。当前没有找到对应主版本的运行环境。现在自动下载并安装 Java {javaMajor} 吗？", "缺少匹配的 Java", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (choice != MessageBoxResult.Yes) return;
                java = await InstallJavaRuntimeAsync(javaMajor);
                SaveSettings();
            }
            Log($"版本 {selected.Id} 使用 Java {javaMajor}：{java}");

            // 上次启动失败过 → 提议安全模式（临时禁用模组）
            string? safeModsMoved = null;
            if (LastLaunchFailed(selected.Id))
            {
                var choice = MessageBox.Show(
                    $"上次启动 {selected.Id} 似乎没有成功。\n\n要用安全模式启动吗？（临时把 mods 文件夹改名，游戏不加载模组，退出后自动还原）",
                    "安全模式", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (choice == MessageBoxResult.Yes) safeModsMoved = DisableModsForSafeMode(selected.Id);
            }
            string natives = Path.Combine(_gameDir, "versions", rootId, "natives");

            // 启动前自检：PCL 也是先把明显会出问题的配置挡住，再谈启动。
            var warnings = new List<string>();
            int memMb = GetMemoryFor(selected.Id);
            if (TotalRamBytes > 0 && memMb * 1024L * 1024L > TotalRamBytes * 0.75)
                warnings.Add($"分配内存 {memMb} MB 超过物理内存的 75%（本机约 {Math.Max(1, TotalRamBytes / 1024 / 1024 / 1024)} GB），系统可能卡死。");
            if (java.Contains("Program Files (x86)", StringComparison.OrdinalIgnoreCase))
                warnings.Add("当前 Java 是 32 位的，内存最多约 1 GB，大型模组包建议换 64 位 Java。");
            try
            {
                // 1.19 起新版本的原生库直接当普通库放在 classpath 上，natives 目录本来就是空的；
                // 只有老版本（classifiers 里带 natives-windows）才真的需要解压到 natives 目录。
                bool needsNatives = false;
                if (meta.TryGetProperty("libraries", out var nativeLibs))
                {
                    foreach (var lib in nativeLibs.EnumerateArray())
                    {
                        if (!IsAllowed(lib)) continue;
                        if (!lib.TryGetProperty("downloads", out var nd) || !nd.TryGetProperty("classifiers", out _)) continue;
                        if (FindNativeClassifier(lib) != null) { needsNatives = true; break; }
                    }
                }
                if (needsNatives && (!Directory.Exists(natives) || Directory.GetFiles(natives).Length == 0))
                    warnings.Add("natives 目录为空，缺少原生库，游戏可能直接崩溃；重新安装一次这个版本可以修复。");
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            if (warnings.Count > 0)
            {
                string text = "启动前检查发现这些问题：\n\n" + string.Join("\n", warnings.Select((w, i) => $"{i + 1}. {w}")) + "\n\n仍要继续启动吗？";
                if (MessageBox.Show(text, "启动前检查", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            }
            var cp = new List<string>(); if (meta.TryGetProperty("libraries", out var libs)) foreach (var lib in libs.EnumerateArray()) if (IsAllowed(lib) && lib.TryGetProperty("downloads", out var dl) && dl.TryGetProperty("artifact", out var art)) { var lp = ResolveLibraryPath(art); if (lp != null && File.Exists(lp)) cp.Add(lp); }
            cp.Add(jarPath);
            string assetIndex = meta.TryGetProperty("assetIndex", out var ai) ? ai.GetProperty("id").GetString()! : selected.Id;
            var vars = new Dictionary<string,string> { ["${natives_directory}"]=natives, ["${launcher_name}"]="MCLauncherRevival", ["${launcher_version}"]="1.2", ["${classpath}"]=string.Join(Path.PathSeparator,cp), ["${classpath_separator}"]=Path.PathSeparator.ToString(), ["${library_directory}"]=Path.Combine(_gameDir,"libraries"), ["${auth_player_name}"]=_username, ["${version_name}"]=selected.Id, ["${game_directory}"]=GameDirForVersion(selected.Id), ["${assets_root}"]=Path.Combine(_gameDir,"assets"), ["${assets_index_name}"]=assetIndex, ["${auth_uuid}"]=_uuid, ["${auth_access_token}"]=_accessToken!, ["${user_type}"]=_userType ?? "legacy", ["${version_type}"]=meta.TryGetProperty("type",out var typ)?typ.GetString()!:"release", ["${user_properties}"]="{}", ["${clientid}"]="", ["${auth_xuid}"]="", ["${auth_session}"]=_accessToken!, ["${game_assets}"]=Path.Combine(_gameDir,"assets","virtual","legacy"), ["${resolution_width}"]="854", ["${resolution_height}"]="480" };
            var args = new List<string>();
            if (meta.TryGetProperty("arguments", out var arguments)) { args.Add("-Xmx"+GetMemoryFor(selected.Id)+"M"); args.AddRange(JvmTuningArgs(javaMajor)); args.Add("-Djava.library.path="+natives); AddArguments(arguments,"jvm",args,vars); if(meta.TryGetProperty("mainClass",out var mc)) args.Add(mc.GetString()!); AddArguments(arguments,"game",args,vars); }
            else
            {
                args.Add("-Djava.library.path=" + natives); args.Add("-cp"); args.Add(vars["${classpath}"]); args.Add("-Xmx" + GetMemoryFor(selected.Id) + "M");
                args.Add("net.minecraft.client.main.Main");
                string legacy = meta.TryGetProperty("minecraftArguments", out var ma) ? ma.GetString() ?? "" : "";
                args.AddRange(legacy.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => ReplaceVars(x, vars)));
                // minecraftArguments 通常已经包含这些参数，只在缺失时补齐，避免同一 flag 出现两次。
                void AddIfMissing(string flag, string value)
                {
                    if (args.Contains(flag)) return;
                    args.Add(flag); args.Add(value);
                }
                AddIfMissing("--version", selected.Id);
                AddIfMissing("--gameDir", GameDirForVersion(selected.Id));
                AddIfMissing("--assetsDir", Path.Combine(_gameDir, "assets"));
                AddIfMissing("--assetIndex", assetIndex);
                AddIfMissing("--uuid", _uuid);
                AddIfMissing("--accessToken", _accessToken!);
                AddIfMissing("--userType", _userType ?? "legacy");
                AddIfMissing("--username", _username);
            }
            if (meta.TryGetProperty("logging",out var logging) && logging.TryGetProperty("client",out var lc) && lc.TryGetProperty("argument",out var la)) { string cfg=Path.Combine(_gameDir,"assets","log_configs",lc.GetProperty("file").GetProperty("id").GetString()??""); if(File.Exists(cfg)) args.Insert(0,ReplaceVars(la.GetString()??"",new Dictionary<string,string>{{"${path}",cfg}})); }
            var psi = new ProcessStartInfo(java) { WorkingDirectory=GameDirForVersion(selected.Id), UseShellExecute=false };
            foreach(var a in args) psi.ArgumentList.Add(a);
            Log("启动命令："+java+" "+MaskLaunchArgs(args));
            MarkLaunch(selected.Id, false);
            var proc=Process.Start(psi) ?? throw new Exception("Java 进程未能启动。");
            // 记录真实退出码：退出码 0 = 正常退出，别让“开起来马上关掉”被误当成失败去劝安全模式。
            try
            {
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, __) =>
                {
                    try
                    {
                        int code = proc.ExitCode;
                        MarkLaunch(selected.Id, code == 0, exited: true, exitCode: code);
                        Log($"Minecraft 进程已退出：退出码 {code}" + (code == 0 ? "（正常退出）" : "（异常退出）"));
                    }
                    catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                };
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            if (safeModsMoved != null)
            {
                try
                {
                    string moved = safeModsMoved;
                    proc.EnableRaisingEvents = true;
                    proc.Exited += (_, __) => RestoreModsAfterSafeMode(selected.Id, moved);
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            }
            // 进程活过一分钟就算这次启动成功，下次不再提示安全模式。
            {
                string launchId = selected.Id;
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(60)); if (!proc.HasExited) MarkLaunch(launchId, true); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                });
            } SetStatus((_offlineMode ? "Minecraft 已通过离线模式启动，进程 PID=" : "Minecraft 已启动，进程 PID=")+proc.Id); Log("Minecraft 进程已启动 PID="+proc.Id+(_offlineMode?"（离线身份）":"（正版身份）"));
        }
        catch(Exception ex) { SetStatus("启动失败："+ex.Message); Log("启动失败："+ex); MessageBox.Show(ex.Message,"启动失败"); }
    }

    private static string ReplaceVars(string value, Dictionary<string,string> vars) { foreach(var kv in vars) value=value.Replace(kv.Key,kv.Value,StringComparison.Ordinal); return value; }

    /// <summary>日志里打印启动命令时隐藏令牌类参数：日志会写盘，也会出现在手机遥控接口里。</summary>
    private static string MaskLaunchArgs(List<string> args)
    {
        var secretFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--accessToken", "--authSession", "--clientId", "--xuid" };
        var parts = new List<string>(args.Count);
        bool maskNext = false;
        foreach (string a in args)
        {
            if (maskNext) { parts.Add("[已隐藏]"); maskNext = false; continue; }
            if (secretFlags.Contains(a)) { parts.Add(a); maskNext = true; continue; }
            int eq = a.IndexOf('=');
            if (eq > 0 && secretFlags.Contains(a[..eq])) { parts.Add(a[..(eq + 1)] + "[已隐藏]"); continue; }
            parts.Add(a.Contains(' ') ? "[带空格参数]" : a);
        }
        return string.Join(" ", parts);
    }
    private static void AddArguments(JsonElement root,string kind,List<string> output,Dictionary<string,string> vars)
    {
        if(!root.TryGetProperty(kind,out var list)) return;
        foreach(var item in list.EnumerateArray())
        {
            JsonElement value=item; if(item.ValueKind==JsonValueKind.Object) { if(!RuleMatches(item)) continue; if(!item.TryGetProperty("value",out value)) continue; }
            if(value.ValueKind==JsonValueKind.String) output.Add(ReplaceVars(value.GetString()!,vars));
            else if(value.ValueKind==JsonValueKind.Array) foreach(var v in value.EnumerateArray()) if(v.ValueKind==JsonValueKind.String) output.Add(ReplaceVars(v.GetString()!,vars));
        }
    }
    private static bool RuleMatches(JsonElement item)
    {
        if(!item.TryGetProperty("rules",out var rules)) return true; bool allow=false;
        foreach(var rule in rules.EnumerateArray()) { bool match=true; if(rule.TryGetProperty("os",out var os)&&os.TryGetProperty("name",out var n)&&n.GetString()!="windows") match=false; if(rule.TryGetProperty("features",out var f)&&f.EnumerateObject().Any()) match=false; if(match) allow=rule.TryGetProperty("action",out var a)&&a.GetString()=="allow"; } return allow;
    }
    private int GetMemory() => MemoryCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(),out int mb) ? mb : MemoryOptions[2];

    /// <summary>取某个版本实际使用的内存：实例设置优先，其次全局。</summary>
    private int GetMemoryFor(string versionId)
        => _instances.TryGetValue(versionId, out var p) && p.Memory.HasValue ? p.Memory.Value : GetMemory();

    /// <summary>第一次运行时按物理内存给个安全默认值：4 GB 及以下给 2048，其它给 4096。</summary>
    private void ApplyRecommendedMemory()
    {
        int mb = TotalRamBytes > 0 && TotalRamBytes <= 4L * 1024 * 1024 * 1024 ? 2048 : 4096;
        MemoryCombo.SelectedIndex = MemoryIndex(mb.ToString());
    }

    /// <summary>把内存值映射成下拉框下标；未知值回落到默认 4096，不再被 Math.Clamp 截成 1024/8192。</summary>
    /// <summary>按 Java 主版本给一套稳妥的 JVM 参数；PCL 也是这么处理「装完就卡」的问题。</summary>
    private static IEnumerable<string> JvmTuningArgs(int javaMajor)
    {
        if (javaMajor >= 9)
        {
            yield return "-XX:+UseG1GC";
            yield return "-XX:G1NewSizePercent=20";
            yield return "-XX:G1ReservePercent=20";
            yield return "-XX:MaxGCPauseMillis=50";
            yield return "-XX:G1HeapRegionSize=32M";
        }
        else if (javaMajor >= 8)
        {
            yield return "-XX:+UseG1GC";
        }
        yield return "-Dfile.encoding=UTF-8";
    }

    private static int MemoryIndex(string? text)
    {
        int mb = int.TryParse(text, out int parsed) ? parsed : MemoryOptions[2];
        int index = Array.IndexOf(MemoryOptions, mb);
        return index >= 0 ? index : 2;
    }
    private string FindJava(int major)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_javaPath) && File.Exists(_javaPath)) candidates.Add(_javaPath);
        string? home = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(home)) candidates.Add(Path.Combine(home, "bin", "java.exe"));
        candidates.Add("java.exe");
        // Also search launcher-managed runtimes, newest compatible Java first.
        string runtimeRoot = Path.Combine(_gameDir, "runtime");
        if (Directory.Exists(runtimeRoot)) candidates.AddRange(Directory.GetFiles(runtimeRoot, "java.exe", SearchOption.AllDirectories));
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if ((File.Exists(candidate) || candidate == "java.exe") && IsJavaCompatible(candidate, major)) { _javaPath = candidate; return candidate; }
        throw new FileNotFoundException($"此 Minecraft 版本需要 Java {major}。没有找到匹配的 Java 主版本。");
    }

    private JsonDocument? TryReadVersionMetadata(string version)
    {
        try { string path = Path.Combine(_gameDir, "versions", version, version + ".json"); return File.Exists(path) ? JsonDocument.Parse(File.ReadAllText(path)) : null; }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return null; }
    }
}
