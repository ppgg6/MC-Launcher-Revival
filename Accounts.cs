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

    private async void MicrosoftLogin_Click(object sender, RoutedEventArgs e)
    {
        string clientId = OAuthClientIdText.Text.Trim();
        if (string.IsNullOrWhiteSpace(clientId)) { MessageBox.Show("请先填写你在 Microsoft Entra 应用注册中创建的 Public client application Client ID。", "需要 Client ID"); return; }
        try
        {
            SetStatus("正在请求 Microsoft 设备代码……");
            using var deviceResp = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode", new FormUrlEncodedContent(new Dictionary<string,string> { ["client_id"] = clientId, ["scope"] = "XboxLive.signin offline_access" }));
            var device = JsonDocument.Parse(await deviceResp.Content.ReadAsStringAsync()).RootElement;
            if (!deviceResp.IsSuccessStatusCode) throw new Exception(device.ToString());
            string code = device.GetProperty("device_code").GetString()!;
            string userCode = device.GetProperty("user_code").GetString()!;
            string verifyUrl = device.TryGetProperty("verification_uri_complete", out var vu) ? vu.GetString()! : device.GetProperty("verification_uri").GetString()!;
            Process.Start(new ProcessStartInfo(verifyUrl) { UseShellExecute = true });
            MessageBox.Show($"请在浏览器登录 Microsoft 账号并输入代码：{userCode}\n完成后点击确定，启动器将继续验证。", "Microsoft 设备登录");
            string? msToken = null;
            int interval = device.TryGetProperty("interval", out var it) ? it.GetInt32() : 5;
            DateTime deadline = DateTime.UtcNow.AddSeconds(device.GetProperty("expires_in").GetInt32());
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(Math.Max(5, interval) * 1000);
                using var poll = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = clientId, ["device_code"] = code }));
                var resultText = await poll.Content.ReadAsStringAsync(); using var result = JsonDocument.Parse(resultText);
                if (poll.IsSuccessStatusCode) { msToken = result.RootElement.GetProperty("access_token").GetString(); if (result.RootElement.TryGetProperty("refresh_token", out var rt)) _refreshToken = rt.GetString(); break; }
                string error = result.RootElement.TryGetProperty("error", out var er) ? er.GetString() ?? "" : "";
                if (error == "authorization_pending") continue;
                if (error == "slow_down") { interval += 5; continue; }
                throw new Exception(resultText);
            }
            if (msToken == null) throw new TimeoutException("Microsoft 登录超时。");
            await CompleteSignInAsync(msToken!);
            SaveAccount();
        }
        catch (Exception ex) { _accessToken = null; _offlineMode = false; UpdateLaunchAvailability(); AccountStatusText.Text = "登录失败"; SetStatus("认证失败：" + ex.Message); Log("认证失败：" + ex); MessageBox.Show(ex.Message, "登录失败"); }
    }

    /// <summary>从 MSA token 走完 Xbox Live → XSTS → Minecraft Services，拿到 Java Profile。</summary>
    private async Task CompleteSignInAsync(string msToken)
    {
        var xbl = await PostJsonAsync("https://user.auth.xboxlive.com/user/authenticate", new { Properties = new { AuthMethod="RPS", SiteName="user.auth.xboxlive.com", RpsTicket="d=" + msToken }, RelyingParty="http://auth.xboxlive.com", TokenType="JWT" });
        string xblToken = xbl.GetProperty("Token").GetString()!;
        string userHash = xbl.GetProperty("DisplayClaims").GetProperty("xui")[0].GetProperty("uhs").GetString()!;
        var xsts = await PostJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize", new { Properties = new { SandboxId="RETAIL", UserTokens = new[] { xblToken } }, RelyingParty="rp://api.minecraftservices.com/", TokenType="JWT" });
        string xstsToken = xsts.GetProperty("Token").GetString()!;
        using var mcResp = await Http.PostAsJsonAsync("https://api.minecraftservices.com/authentication/login_with_xbox", new { identityToken = $"XBL3.0 x={userHash};{xstsToken}" });
        using var mcDoc = JsonDocument.Parse(await mcResp.Content.ReadAsStringAsync()); mcResp.EnsureSuccessStatusCode();
        _accessToken = mcDoc.RootElement.GetProperty("access_token").GetString();
        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
        profileRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _accessToken);
        using var profileResp = await Http.SendAsync(profileRequest);
        using var profile = JsonDocument.Parse(await profileResp.Content.ReadAsStringAsync()); profileResp.EnsureSuccessStatusCode();
        _uuid = profile.RootElement.GetProperty("id").GetString();
        _username = profile.RootElement.GetProperty("name").GetString();
        _userType = "msa"; _offlineMode = false;
        PlayerNameText.Text = _username;
        AccountStatusText.Text = "已登录正版 · " + _username;
        UpdateLaunchAvailability();
        Log("Microsoft → Xbox Live → XSTS → Minecraft Services 认证成功；已获取 Java Profile。");
        SetStatus("正版账号认证成功。");
    }

    private string AccountPath => Path.Combine(Path.GetDirectoryName(SettingsPath)!, "account.bin");

    /// <summary>刷新令牌用 DPAPI 加密存盘，下次启动免登录。</summary>
    private void SaveAccount()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_refreshToken) || string.IsNullOrWhiteSpace(_uuid)) return;
            string payload = JsonSerializer.Serialize(new { refreshToken = _refreshToken, uuid = _uuid, name = _username, userType = _userType });
            byte[] bytes = System.Security.Cryptography.ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(payload), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(AccountPath)!);
            WriteAllBytesAtomic(AccountPath, bytes);
            Log("账号凭据已加密保存。");
        }
        catch (Exception ex) { Log("保存账号失败：" + ex.Message); }
    }

    private sealed record SavedAccount(string RefreshToken, string Uuid, string? Name);

    private SavedAccount? LoadAccount()
    {
        try
        {
            if (!File.Exists(AccountPath)) return null;
            byte[] bytes = System.Security.Cryptography.ProtectedData.Unprotect(
                File.ReadAllBytes(AccountPath), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            using var doc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes));
            string? rt = doc.RootElement.TryGetProperty("refreshToken", out var r) ? r.GetString() : null;
            string? uuid = doc.RootElement.TryGetProperty("uuid", out var u) ? u.GetString() : null;
            string? name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(rt) || string.IsNullOrWhiteSpace(uuid)) return null;
            return new SavedAccount(rt!, uuid!, name);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); return null; }
    }

    private void ClearAccount()
    {
        try { if (File.Exists(AccountPath)) File.Delete(AccountPath); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
    }

    /// <summary>启动时用刷新令牌静默恢复正版账号。</summary>
    private async Task RestoreAccountAsync()
    {
        var saved = LoadAccount();
        if (saved == null) return;
        string clientId = OAuthClientIdText.Text.Trim();
        if (string.IsNullOrWhiteSpace(clientId)) { Log("已保存账号，但设置里没有 OAuth Client ID，无法自动恢复。"); return; }
        try
        {
            SetStatus("正在恢复上次的账号……");
            using var resp = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = clientId,
                    ["refresh_token"] = saved.RefreshToken,
                    ["scope"] = "XboxLive.signin offline_access"
                }));
            string text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) { Log("刷新令牌失效，需要重新登录。"); return; }
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("refresh_token", out var rt)) _refreshToken = rt.GetString();
            else _refreshToken = saved.RefreshToken;
            await CompleteSignInAsync(doc.RootElement.GetProperty("access_token").GetString()!);
            SaveAccount();
            Log("已自动恢复微软账号：" + _username);
        }
        catch (Exception ex)
        {
            Log("自动恢复账号失败：" + ex.Message);
            SetStatus("账号自动恢复失败，可以手动重新登录。");
        }
    }
}
