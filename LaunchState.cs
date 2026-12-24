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

    /// <summary>记录一次启动结果，用于下次判断要不要进安全模式。</summary>
    private string LaunchStampPath(string versionId) => Path.Combine(_gameDir, "versions", versionId, "xlauncher-last-launch.json");

    private void MarkLaunch(string versionId, bool ok, bool exited = false, int? exitCode = null)
    {
        try
        {
            string dir = Path.GetDirectoryName(LaunchStampPath(versionId))!;
            Directory.CreateDirectory(dir);
            WriteAllTextAtomic(LaunchStampPath(versionId), JsonSerializer.Serialize(new { ok, exited, exitCode, at = DateTime.Now }));
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
    }

    private bool LastLaunchFailed(string versionId)
    {
        try
        {
            string path = LaunchStampPath(versionId);
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            if (r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return false;
            // 只有确实异常退出（有非 0 退出码）才劝进安全模式；启动器自己关掉/没记录到退出的不算。
            bool exited = r.TryGetProperty("exited", out var e) && e.ValueKind == JsonValueKind.True;
            int code = r.TryGetProperty("exitCode", out var c) && c.TryGetInt32(out var v) ? v : 0;
            return exited && code != 0;
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return false; }
    }

    /// <summary>安全模式：把 mods 改名，游戏就不加载模组；进程退出后自动改回来。</summary>
    private string? DisableModsForSafeMode(string versionId)
    {
        try
        {
            string mods = Path.Combine(GameDirForVersion(versionId), "mods");
            if (!Directory.Exists(mods)) return null;
            string moved = mods + ".safe-" + DateTime.Now.ToString("HHmmss");
            Directory.Move(mods, moved);
            Directory.CreateDirectory(mods);
            Log("安全模式：mods 已临时改名 → " + Path.GetFileName(moved));
            return moved;
        }
        catch (Exception ex) { Log("安全模式改名失败：" + ex.Message); return null; }
    }

    private void RestoreModsAfterSafeMode(string versionId, string? movedDir)
    {
        if (string.IsNullOrWhiteSpace(movedDir)) return;
        try
        {
            string mods = Path.Combine(GameDirForVersion(versionId), "mods");
            if (Directory.Exists(movedDir))
            {
                if (Directory.Exists(mods) && !Directory.EnumerateFileSystemEntries(mods).Any()) Directory.Delete(mods, true);
                Directory.Move(movedDir, mods);
                Log("安全模式结束，mods 已还原。");
            }
        }
        catch (Exception ex) { Log("还原 mods 失败：" + ex.Message + "，手动改名回来即可：" + movedDir); }
    }

    private void OfflineLogin_Click(object sender, RoutedEventArgs e)
    {
        string name = PlayerNameText.Text.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9_]{3,16}$"))
        {
            MessageBox.Show("离线昵称必须为 3–16 位，只能使用英文字母、数字和下划线。", "昵称格式不正确");
            return;
        }

        // Minecraft Java offline profile UUID: UUID.nameUUIDFromBytes("OfflinePlayer:" + name).
        _username = name;
        _uuid = OfflineUuid(name);
        _accessToken = "0"; // Offline sessions are not authenticated by Mojang/Microsoft.
        _userType = "legacy";
        _offlineMode = true;
        AccountStatusText.Text = "离线账户 · " + name + "（未验证）";
        UpdateLaunchAvailability();
        Log($"已切换到离线本地账户：{name}；该身份不具备正版服务器认证。UUID={_uuid}");
        SetStatus("离线模式已启用。可启动本地已完整安装的版本；正版服务器、Realms 等服务不可用。");
    }

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        _accessToken = null; _uuid = null; _username = null; _userType = null; _offlineMode = false; _refreshToken = null; ClearAccount();
        AccountStatusText.Text = "未登录";
        UpdateLaunchAvailability();
        SetStatus("已退出当前账户。请选择微软正版登录或离线本地账户。");
    }

    private static string OfflineUuid(string playerName)
    {
        byte[] bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("OfflinePlayer:" + playerName));
        // Match java.util.UUID.nameUUIDFromBytes(): set UUID version 3 and RFC 4122 variant bits.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        string hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private void UpdateLaunchAvailability()
    {
        bool hasIdentity = !string.IsNullOrWhiteSpace(_username) && !string.IsNullOrWhiteSpace(_uuid) && !string.IsNullOrWhiteSpace(_accessToken);
        bool hasVersion = VersionsList.SelectedItem is VersionRow vr && VersionLooksInstalled(vr.Id);
        LaunchButton.IsEnabled = hasIdentity && hasVersion;
    }

    /// <summary>启动时按设置检查已安装版本，只记日志，不改动版本列表。</summary>
    private void CheckInstalledVersions()
    {
        if (!_autoCheckInstalled) { Log("已跳过启动时的已安装版本检查（可在设置中重新开启）。"); return; }
        try
        {
            var versionsDir = Path.Combine(_gameDir, "versions");
            if (!Directory.Exists(versionsDir)) { Log("启动检查：游戏目录里还没有 versions 子目录。"); return; }
            int count = Directory.GetDirectories(versionsDir).Count(dir =>
            {
                string id = Path.GetFileName(dir);
                return File.Exists(Path.Combine(dir, id + ".jar")) && File.Exists(Path.Combine(dir, id + ".json"));
            });
            Log($"启动检查：游戏目录中已完整安装 {count} 个版本。");
        }
        catch (Exception ex) { Log("启动检查失败：" + ex.Message); }
    }

    private async Task<JsonElement> PostJsonAsync(string url, object body)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = null });
        using var response = await Http.PostAsync(url, new StringContent(json, System.Text.Encoding.UTF8, "application/json")); string content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content); if (!response.IsSuccessStatusCode) throw new Exception(content); return doc.RootElement.Clone();
    }
}
