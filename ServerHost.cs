using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace MC_Launcher_Revival;

/// <summary>
/// 一键开服：下载原版 / Paper 服务端 → 写 eula 与 server.properties → 用匹配的 Java 启动 →
/// 内嵌控制台（命令输入 / 输出）+ 局域网地址 + 尝试 UPnP 端口映射。
/// 文件放在 &lt;游戏目录&gt;/server/。
/// </summary>
public partial class MainWindow
{
    private void OneClickServer_Click(object sender, RoutedEventArgs e)
    {
        string selectedRoot = "";
        string selected = SelectedVersionId();
        if (!string.IsNullOrWhiteSpace(selected))
        {
            try { selectedRoot = ResolveRootVersion(selected); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); selectedRoot = selected; }
        }

        var win = new Window
        {
            Title = "X · 一键开服", Width = 860, Height = 680, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White
        };
        var root = new DockPanel { Margin = new Thickness(16) };

        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = "一键开服", FontSize = 24, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = "下载服务端、写 eula 与配置、启动并在这里看控制台。文件放在 游戏目录/server。",
            Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0, 4, 0, 10), TextWrapping = TextWrapping.Wrap
        });
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var mcBox = new TextBox { Width = 110, Text = selectedRoot };
        var typeBox = new ComboBox { Width = 110, ItemsSource = new[] { "原版 Vanilla", "Paper" }, SelectedIndex = 0 };
        var portBox = new TextBox { Width = 70, Text = "25565" };
        var memBox = new ComboBox { Width = 86, ItemsSource = new[] { "1024", "2048", "4096", "8192", "16384" }, SelectedItem = GetMemory().ToString() };
        options.Children.Add(new TextBlock { Text = "Minecraft 版本", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        options.Children.Add(mcBox);
        options.Children.Add(new TextBlock { Text = "服务端", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 4, 0) });
        options.Children.Add(typeBox);
        options.Children.Add(new TextBlock { Text = "端口", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 4, 0) });
        options.Children.Add(portBox);
        options.Children.Add(new TextBlock { Text = "内存 MB", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 4, 0) });
        options.Children.Add(memBox);
        DockPanel.SetDock(options, Dock.Top);
        root.Children.Add(options);

        var options2 = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        var offlineBox = new CheckBox { Content = "离线模式（online-mode=false，不验证正版）", Margin = new Thickness(0, 6, 0, 0) };
        var upnpBox = new CheckBox { Content = "自动尝试 UPnP 端口映射", IsChecked = true, Margin = new Thickness(14, 6, 0, 0) };
        var eulaBox = new CheckBox { Content = "我已阅读并同意 Minecraft EULA（aka.ms/MinecraftEULA）", Margin = new Thickness(14, 6, 0, 0) };
        var startBtn = new Button { Content = "下载服务端并开服", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 10, 0, 0), Background = System.Windows.Media.Brushes.SteelBlue, Foreground = System.Windows.Media.Brushes.White };
        var stopBtn = new Button { Content = "停止服务器", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(8, 10, 0, 0), IsEnabled = false };
        options2.Children.Add(offlineBox);
        options2.Children.Add(upnpBox);
        options2.Children.Add(eulaBox);
        options2.Children.Add(startBtn);
        options2.Children.Add(stopBtn);
        DockPanel.SetDock(options2, Dock.Top);
        root.Children.Add(options2);

        var addrText = new TextBlock { Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(addrText, Dock.Top);
        root.Children.Add(addrText);

        var cmdRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var cmdBox = new TextBox { Width = 560, IsEnabled = false, ToolTip = "服务器命令，比如 list / op 名字 / stop" };
        var cmdSend = new Button { Content = "发送命令", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        cmdRow.Children.Add(cmdBox);
        cmdRow.Children.Add(cmdSend);
        DockPanel.SetDock(cmdRow, Dock.Bottom);
        root.Children.Add(cmdRow);

        var logBox = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Background = System.Windows.Media.Brushes.White,
            BorderBrush = System.Windows.Media.Brushes.Gainsboro, Padding = new Thickness(8)
        };
        root.Children.Add(logBox);

        Process? proc = null;

        void Append(string line)
        {
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    logBox.AppendText(line + Environment.NewLine);
                    logBox.ScrollToEnd();
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            });
        }

        startBtn.Click += async (_, __) =>
        {
            if (eulaBox.IsChecked != true) { MessageBox.Show(win, "请先勾选同意 Minecraft EULA。", "需要同意 EULA"); return; }
            if (!int.TryParse(portBox.Text.Trim(), out int port) || port < 1 || port > 65535) { MessageBox.Show(win, "端口要是 1-65535 的数字。", "端口不对"); return; }
            string mc = mcBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(mc)) { MessageBox.Show(win, "请填 Minecraft 版本号，比如 1.21.1。", "缺版本号"); return; }
            if (proc != null && !proc.HasExited) { MessageBox.Show(win, "服务器已经在跑了。", "已经在跑"); return; }

            startBtn.IsEnabled = false;
            try
            {
                string dir = Path.Combine(_gameDir, "server");
                Directory.CreateDirectory(dir);
                string jarPath = Path.Combine(dir, "server.jar");
                bool paper = typeBox.SelectedIndex == 1;

                Append($"[启动器] 正在准备 Minecraft {mc} · {(paper ? "Paper" : "原版")} ……");
                string url;
                string? sha1 = null, sha256 = null;
                long? size = null;
                if (paper)
                {
                    (url, sha256, size) = await ResolvePaperServerAsync(mc);
                }
                else
                {
                    (url, sha1, size) = await ResolveVanillaServerAsync(mc);
                }
                Append("[启动器] 下载服务端：" + url);
                await DownloadAndVerifyAsync(url, jarPath, sha1, size, sha256);

                File.WriteAllText(Path.Combine(dir, "eula.txt"), "eula=true\n");
                WriteServerProperties(dir, port, offlineBox.IsChecked == true);

                int javaMajor = JavaMajorFor(mc);
                try
                {
                    // 版本 JSON 里写着这个版本要哪个 Java（26.1 这种新年份版本号按版本号猜不出来）。
                    using var manifestDoc = JsonDocument.Parse(await FetchBytesAsync(ManifestUrl));
                    var entry = manifestDoc.RootElement.GetProperty("versions").EnumerateArray()
                        .FirstOrDefault(v => string.Equals(v.GetProperty("id").GetString(), mc, StringComparison.OrdinalIgnoreCase));
                    if (entry.ValueKind == JsonValueKind.Object)
                    {
                        string? metaUrl = entry.GetProperty("url").GetString();
                        if (!string.IsNullOrWhiteSpace(metaUrl))
                        {
                            using var versionDoc = JsonDocument.Parse(await FetchBytesAsync(metaUrl!));
                            if (versionDoc.RootElement.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var jm)) javaMajor = jm.GetInt32();
                        }
                    }
                }
                catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                string java;
                try { java = FindJava(javaMajor); }
                catch (FileNotFoundException)
                {
                    throw new InvalidOperationException($"开服需要 Java {javaMajor}，请先到「Java 环境 → 管理中心」安装或用「任意版本 Java 安装」。");
                }

                int mem = int.TryParse(memBox.SelectedItem?.ToString(), out int m) ? m : 2048;
                var psi = new ProcessStartInfo(java)
                {
                    WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
                };
                psi.ArgumentList.Add($"-Xms{mem}M");
                psi.ArgumentList.Add($"-Xmx{mem}M");
                psi.ArgumentList.Add("-jar");
                psi.ArgumentList.Add(jarPath);
                psi.ArgumentList.Add("nogui");

                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.OutputDataReceived += (_, ea) => { if (ea.Data != null) Append(ea.Data); };
                p.ErrorDataReceived += (_, ea) => { if (ea.Data != null) Append(ea.Data); };
                p.Exited += (_, __) =>
                {
                    try
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            Append("[启动器] 服务器进程已退出。");
                            startBtn.IsEnabled = true;
                            stopBtn.IsEnabled = false;
                            cmdBox.IsEnabled = false;
                        });
                    }
                    catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                };

                Append("[启动器] " + java + " " + string.Join(" ", psi.ArgumentList));
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                proc = p;
                stopBtn.IsEnabled = true;
                cmdBox.IsEnabled = true;

                string lan = LocalIPv4();
                string msg = $"局域网地址：{lan}:{port}";
                Append("[启动器] " + msg + "（同一局域网的人在你电脑上用「添加服务器」填这个）");
                addrText.Text = msg;

                if (upnpBox.IsChecked == true)
                {
                    string r = await TryUpnpMapAsync(port, lan);
                    Append("[UPnP] " + r);
                    if (r.StartsWith("UPnP 映射成功", StringComparison.Ordinal))
                        addrText.Text = msg + "  ·  " + r.Replace("UPnP 映射成功", "");
                }
            }
            catch (Exception ex)
            {
                Append("[错误] " + ex.Message);
                MessageBox.Show(win, ex.Message, "开服失败");
                startBtn.IsEnabled = true;
            }
        };

        stopBtn.Click += (_, __) =>
        {
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.StandardInput.WriteLine("stop");
                    proc.StandardInput.Flush();
                    Append("[启动器] 已发送 stop（服务器会先保存世界再退出）");
                }
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        };

        cmdSend.Click += (_, __) =>
        {
            if (proc == null || proc.HasExited) return;
            try
            {
                proc.StandardInput.WriteLine(cmdBox.Text);
                proc.StandardInput.Flush();
                cmdBox.Clear();
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        };

        win.Closing += (_, ev) =>
        {
            if (proc != null && !proc.HasExited)
            {
                if (MessageBox.Show(win, "服务器还在运行。确定要关闭窗口并让服务器保存世界后停止吗？", "服务器还在跑",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    ev.Cancel = true;
                    return;
                }
                try { proc.StandardInput.WriteLine("stop"); proc.StandardInput.Flush(); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            }
        };

        win.Content = root;
        win.ShowDialog();
    }

    /// <summary>原版服务端：从版本 JSON 的 downloads.server 取。</summary>
    private async Task<(string Url, string? Sha1, long? Size)> ResolveVanillaServerAsync(string mcVersion)
    {
        string? versionUrl = _versions.FirstOrDefault(v => string.Equals(v.Id, mcVersion, StringComparison.OrdinalIgnoreCase))?.Url;
        if (string.IsNullOrWhiteSpace(versionUrl))
        {
            using var md = JsonDocument.Parse(await FetchStringAsync(ManifestUrl));
            foreach (var v in md.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (v.TryGetProperty("id", out var id) && string.Equals(id.GetString(), mcVersion, StringComparison.OrdinalIgnoreCase))
                {
                    versionUrl = v.GetProperty("url").GetString();
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(versionUrl)) throw new InvalidDataException($"找不到 Minecraft {mcVersion} 的版本信息。");

        using var vd = JsonDocument.Parse(await FetchStringAsync(versionUrl));
        if (!vd.RootElement.TryGetProperty("downloads", out var downloads) || !downloads.TryGetProperty("server", out var server))
            throw new InvalidDataException($"Minecraft {mcVersion} 没有服务端下载（太老的版本可能没有）。");
        string url = server.GetProperty("url").GetString() ?? throw new InvalidDataException("服务端下载地址缺失。");
        string? sha1 = server.TryGetProperty("sha1", out var s) ? s.GetString() : null;
        long? size = server.TryGetProperty("size", out var sz) ? sz.GetInt64() : null;
        return (url, sha1, size);
    }

    /// <summary>Paper 服务端：fill.papermc.io v3，取最新 STABLE 构建。</summary>
    private async Task<(string Url, string? Sha256, long? Size)> ResolvePaperServerAsync(string mcVersion)
    {
        string json = await FetchStringAsync($"https://fill.papermc.io/v3/projects/paper/versions/{Uri.EscapeDataString(mcVersion)}/builds");
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            throw new InvalidDataException($"Paper 没有 Minecraft {mcVersion} 的构建。");

        JsonElement? picked = null;
        foreach (var build in doc.RootElement.EnumerateArray())
        {
            if (build.TryGetProperty("channel", out var ch) && string.Equals(ch.GetString(), "STABLE", StringComparison.OrdinalIgnoreCase))
            {
                picked = build;
                break;
            }
        }
        picked ??= doc.RootElement[0];

        var downloads = picked.Value.GetProperty("downloads");
        if (!downloads.TryGetProperty("server:default", out var dl)) throw new InvalidDataException("Paper 返回的数据里没有服务端下载项。");
        string url = dl.GetProperty("url").GetString() ?? throw new InvalidDataException("Paper 服务端下载地址缺失。");
        string? sha256 = dl.TryGetProperty("checksums", out var cs) && cs.TryGetProperty("sha256", out var h) ? h.GetString() : null;
        long? size = dl.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : null;
        return (url, sha256, size);
    }

    private static void WriteServerProperties(string dir, int port, bool offline)
    {
        string path = Path.Combine(dir, "server.properties");
        var lines = File.Exists(path)
            ? File.ReadAllLines(path).ToList()
            : new List<string>
            {
                "# Minecraft server properties", "allow-flight=false", "allow-nether=true",
                "difficulty=easy", "enable-command-block=false", "enforce-whitelist=false",
                "gamemode=survival", "hardcore=false", "level-name=world", "max-players=20",
                "motd=A Minecraft Server", "online-mode=true", "pvp=true",
                "server-ip=", "server-port=25565", "view-distance=10", "simulation-distance=10", "white-list=false"
            };
        void Set(string key, string value)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith(key + "=", StringComparison.Ordinal)) { lines[i] = key + "=" + value; return; }
            }
            lines.Add(key + "=" + value);
        }
        Set("server-port", port.ToString());
        Set("online-mode", offline ? "false" : "true");
        WriteAllTextAtomic(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
    }

    /// <summary>用 SSDP 找路由器，SOAP 调 WANIPConnection 做 TCP 端口映射，顺便拿外网 IP。失败就返回原因，不抛。</summary>
    private static async Task<string> TryUpnpMapAsync(int port, string lanIp)
    {
        try
        {
            string? location = null;
            using (var udp = new UdpClient())
            {
                var req = "M-SEARCH * HTTP/1.1\r\n" +
                          "HOST: 239.255.255.250:1900\r\n" +
                          "MAN: \"ssdp:discover\"\r\n" +
                          "MX: 2\r\n" +
                          "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
                byte[] data = Encoding.ASCII.GetBytes(req);
                await udp.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (true)
                {
                    try
                    {
                        var r = await udp.ReceiveAsync(cts.Token);
                        string text = Encoding.ASCII.GetString(r.Buffer);
                        foreach (string line in text.Split('\n'))
                        {
                            if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) location = line[9..].Trim();
                        }
                        if (location != null) break;
                    }
                    catch (OperationCanceledException) { break; }
                }
            }
            if (location == null) return "没有发现 UPnP 路由器（请手动把 TCP " + port + " 转发到 " + lanIp + "）";

            var baseUri = new Uri(location);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            string desc = await http.GetStringAsync(baseUri);
            var doc = System.Xml.Linq.XDocument.Parse(desc);
            string? controlUrl = null, serviceType = null;
            foreach (var svc in doc.Descendants().Where(x => x.Name.LocalName == "service"))
            {
                string? type = svc.Elements().FirstOrDefault(x => x.Name.LocalName == "serviceType")?.Value;
                if (type != null && type.Contains("WANIPConnection"))
                {
                    serviceType = type;
                    controlUrl = svc.Elements().FirstOrDefault(x => x.Name.LocalName == "controlURL")?.Value;
                    break;
                }
            }
            if (controlUrl == null || serviceType == null)
                return "路由器不认识 UPnP 端口映射（WANIPConnection 缺失），请手动转发 TCP " + port;

            string control = new Uri(baseUri, controlUrl).ToString();
            string envelope = "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:AddPortMapping xmlns:u=\"" + serviceType + "\">" +
                "<NewExternalPort>" + port + "</NewExternalPort>" +
                "<NewProtocol>TCP</NewProtocol>" +
                "<NewInternalPort>" + port + "</NewInternalPort>" +
                "<NewInternalClient>" + lanIp + "</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                "<NewPortMappingDescription>XLauncher</NewPortMappingDescription>" +
                "<NewLeaseDuration>0</NewLeaseDuration>" +
                "</u:AddPortMapping></s:Body></s:Envelope>";
            using var content = new StringContent(envelope, Encoding.UTF8, "text/xml");
            content.Headers.Add("SOAPAction", "\"" + serviceType + "#AddPortMapping\"");
            using var resp = await http.PostAsync(control, content);
            if (!resp.IsSuccessStatusCode) return "UPnP 端口映射失败（路由器返回 " + (int)resp.StatusCode + "）";

            string ip = "";
            try
            {
                string ipEnvelope = "<?xml version=\"1.0\"?>" +
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    "<s:Body><u:GetExternalIPAddress xmlns:u=\"" + serviceType + "\"></u:GetExternalIPAddress></s:Body></s:Envelope>";
                using var ipContent = new StringContent(ipEnvelope, Encoding.UTF8, "text/xml");
                ipContent.Headers.Add("SOAPAction", "\"" + serviceType + "#GetExternalIPAddress\"");
                using var ipResp = await http.PostAsync(control, ipContent);
                string body = await ipResp.Content.ReadAsStringAsync();
                var m = System.Text.RegularExpressions.Regex.Match(body, @"<NewExternalIPAddress>([^<]+)</NewExternalIPAddress>");
                if (m.Success) ip = m.Groups[1].Value;
            }
            catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
            return "UPnP 映射成功" + (ip.Length > 0 ? "：外网地址 " + ip + ":" + port : "") + "（能不能连上取决于运营商是否给公网 IP）";
        }
        catch (Exception ex)
        {
            return "UPnP 失败：" + ex.Message;
        }
    }
}
