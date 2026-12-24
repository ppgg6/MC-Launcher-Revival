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

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetStatus("正在检查更新……");
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/ppgg6/MC-Launcher-Revival/releases/latest");
            req.Headers.UserAgent.ParseAdd("XLauncher/5.0");
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            string tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            string url = doc.RootElement.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
            string current = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0";
            SetStatus($"最新版本：{tag}（当前 {current}）");
            string? assetUrl = null, assetDigest = null;
            long? assetSize = null;
            if (doc.RootElement.TryGetProperty("assets", out var assets))
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    assetUrl = a.TryGetProperty("browser_download_url", out var d) ? d.GetString() : null;
                    if (a.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String) assetDigest = dg.GetString();
                    if (a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s)) assetSize = s;
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(assetUrl))
            {
                if (MessageBox.Show($"发现新版本 {tag}（当前 {current}）。\n\n要现在下载并自动替换当前程序吗？\n替换后启动器会自己重启。", "自动更新",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                SetStatus("正在下载新版本……");
                string temp = Path.Combine(Path.GetTempPath(), "XLauncher-update.exe");
                await DownloadAndVerifyAsync(assetUrl!, temp, null, assetSize);
                // GitHub Release API 现在会给 digest（形如 sha256:…）。有摘要就核对，别再“下完直接换自己”。
                if (assetDigest != null && assetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    await using var updateFs = File.OpenRead(temp);
                    string got = Convert.ToHexString(await SHA256.HashDataAsync(updateFs)).ToLowerInvariant();
                    string expected = assetDigest["sha256:".Length..];
                    if (!string.Equals(got, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(temp); } catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
                        throw new InvalidDataException("更新包 SHA-256 校验失败，已中止替换（文件已删除）。");
                    }
                    Log("更新包 SHA-256 校验通过。");
                }
                else Log("这个 Release 没有提供 SHA-256 摘要，只按文件大小校验下载。");
                string currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrWhiteSpace(currentExe)) throw new InvalidOperationException("拿不到当前程序路径，无法自动替换。");
                string bat = Path.Combine(Path.GetTempPath(), "xlauncher-update.bat");
                // 更稳的替换脚本：等旧进程真的退出 → 备份旧 exe → 最多重试 10 次替换（防被杀软/索引器短暂占用）
                // → 失败就把备份还原 → 启动 exe。比原来“固定等 2 秒 + 一次 move”可靠。
                string pid = Process.GetCurrentProcess().Id.ToString();
                string batText = string.Join("\r\n", new[]
                {
                    "@echo off",
                    "setlocal enabledelayedexpansion",
                    "set \"NEW=" + temp + "\"",
                    "set \"TARGET=" + currentExe + "\"",
                    "set \"BAK=%TARGET%.old\"",
                    "set \"APP_PID=" + pid + "\"",
                    "for /l %%i in (1,1,60) do (",
                    "  tasklist /FI \"PID eq %APP_PID%\" 2>nul | find \"%APP_PID%\" >nul",
                    "  if errorlevel 1 goto ready",
                    "  timeout /t 1 >nul",
                    ")",
                    ":ready",
                    "if exist \"%TARGET%\" copy /y \"%TARGET%\" \"%BAK%\" >nul 2>&1",
                    "set OK=0",
                    "for /l %%i in (1,1,10) do (",
                    "  move /y \"%NEW%\" \"%TARGET%\" >nul 2>&1",
                    "  if exist \"%TARGET%\" if not exist \"%NEW%\" set OK=1",
                    "  if \"!OK!\"==\"1\" goto moved",
                    "  timeout /t 1 >nul",
                    ")",
                    ":moved",
                    "if \"!OK!\"==\"0\" if exist \"%BAK%\" copy /y \"%BAK%\" \"%TARGET%\" >nul 2>&1",
                    "start \"\" \"%TARGET%\"",
                    "del \"%~f0\" >nul 2>&1",
                    ""
                });
                WriteAllTextAtomic(bat, batText);
                Process.Start(new ProcessStartInfo(bat) { UseShellExecute = true, CreateNoWindow = true });
                Application.Current.Shutdown();
                return;
            }

            var result = MessageBox.Show($"最新发布：{tag}\n当前版本：{current}\n\n这个 release 没有可直接替换的 exe，要打开下载页面吗？", "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result == MessageBoxResult.Yes && !string.IsNullOrWhiteSpace(url))
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("检查更新失败：" + ex.Message);
            Log("检查更新失败：" + ex);
        }
    }

    /// <summary>画一个基础人物：按标准 64×64 皮肤 UV 分区铺色（头/身/四肢 + 简单五官）。</summary>
    private static void PaintBaseSkin(byte[] px)
    {
        void Rect(int x0, int y0, int w, int h, byte r, byte g, byte b)
        {
            for (int y = y0; y < y0 + h && y < 64; y++)
                for (int x = x0; x < x0 + w && x < 64; x++)
                {
                    int i = (y * 64 + x) * 4;
                    px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255;
                }
        }

        byte skinR = 240, skinG = 200, skinB = 160;   // 肤色
        byte hairR = 58, hairG = 91, hairB = 160;     // 蓝发（对应鲸鱼娘）
        byte shirtR = 46, shirtG = 74, shirtB = 125;  // 深蓝上衣
        byte apronR = 255, apronG = 255, apronB = 255;
        byte pantsR = 31, pantsG = 51, pantsB = 88;
        byte shoeR = 43, shoeG = 43, shoeB = 43;

        // 头：六个面都铺肤色，顶面和后脑加头发
        Rect(0, 0, 32, 16, skinR, skinG, skinB);
        Rect(8, 0, 16, 8, hairR, hairG, hairB);    // 头顶
        Rect(24, 8, 8, 8, hairR, hairG, hairB);    // 后脑
        Rect(8, 8, 8, 2, hairR, hairG, hairB);     // 刘海
        Rect(10, 12, 2, 2, 40, 40, 40);            // 左眼
        Rect(14, 12, 2, 2, 40, 40, 40);            // 右眼

        // 身体：上衣 + 围裙
        Rect(16, 16, 24, 16, shirtR, shirtG, shirtB);
        Rect(20, 24, 8, 8, apronR, apronG, apronB);

        // 右臂 / 左臂：肤色 + 短袖
        Rect(40, 16, 16, 16, skinR, skinG, skinB);
        Rect(44, 16, 4, 6, shirtR, shirtG, shirtB);
        Rect(32, 48, 16, 16, skinR, skinG, skinB);
        Rect(36, 48, 4, 6, shirtR, shirtG, shirtB);

        // 右腿 / 左腿：裤子 + 鞋
        Rect(0, 16, 16, 16, pantsR, pantsG, pantsB);
        Rect(4, 28, 4, 4, shoeR, shoeG, shoeB);
        Rect(16, 48, 16, 16, pantsR, pantsG, pantsB);
        Rect(20, 60, 4, 4, shoeR, shoeG, shoeB);
    }

    private void SkinEditor_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title = "X · 皮肤编辑器（64×64）", Width = 620, Height = 720, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White
        };

        var bmp = new System.Windows.Media.Imaging.WriteableBitmap(64, 64, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null);
        var pixels = new byte[64 * 64 * 4];
        void Flush() => bmp.WritePixels(new Int32Rect(0, 0, 64, 64), pixels, 64 * 4, 0);
        Flush();

        var image = new Image
        {
            Width = 512, Height = 512, Stretch = System.Windows.Media.Stretch.Fill,
            Source = bmp, Cursor = System.Windows.Input.Cursors.Pen
        };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(image, System.Windows.Media.BitmapScalingMode.NearestNeighbor);

        Color current = Colors.White;

        void Paint(Point pos, bool erase)
        {
            int x = (int)(pos.X / image.ActualWidth * 64), y = (int)(pos.Y / image.ActualHeight * 64);
            if (x < 0 || y < 0 || x >= 64 || y >= 64) return;
            int i = (y * 64 + x) * 4;
            if (erase) { pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 0; pixels[i + 3] = 0; }
            else { pixels[i] = current.B; pixels[i + 1] = current.G; pixels[i + 2] = current.R; pixels[i + 3] = 255; }
            Flush();
        }

        image.MouseDown += (_, ev) => { if (ev.LeftButton == System.Windows.Input.MouseButtonState.Pressed) Paint(ev.GetPosition(image), false); };
        image.MouseMove += (_, ev) => { if (ev.LeftButton == System.Windows.Input.MouseButtonState.Pressed) Paint(ev.GetPosition(image), false); };
        image.MouseRightButtonDown += (_, ev) => Paint(ev.GetPosition(image), true);
        image.MouseMove += (_, ev) => { if (ev.RightButton == System.Windows.Input.MouseButtonState.Pressed) Paint(ev.GetPosition(image), true); };

        var palette = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        Color[] colors = {
            Colors.White, Colors.Black, Color.FromRgb(0xE8,0xB4,0x9A), Color.FromRgb(0xC6,0x8B,0x6B),
            Color.FromRgb(0xFF,0x3B,0x3B), Color.FromRgb(0xFF,0x9A,0x3D), Color.FromRgb(0xFF,0xE0,0x5A), Color.FromRgb(0x6B,0xD3,0x4E),
            Color.FromRgb(0x2F,0xA8,0x8C), Color.FromRgb(0x4A,0x9B,0xFF), Color.FromRgb(0x33,0x45,0x99), Color.FromRgb(0x8F,0x5A,0xD6),
            Color.FromRgb(0xE0,0x4F,0xB8), Color.FromRgb(0x7A,0x4E,0x32), Color.FromRgb(0x9C,0x9C,0x9C), Color.FromRgb(0x3A,0x3A,0x3A)
        };
        foreach (var c in colors)
        {
            var sw = new Border { Width = 30, Height = 30, Margin = new Thickness(4), CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(c), BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand };
            var capture = c;
            sw.MouseLeftButtonDown += (_, __) => { current = capture; };
            palette.Children.Add(sw);
        }

        var import = new Button { Content = "导入皮肤 PNG" };
        import.Click += (_, __) =>
        {
            var dlg = new OpenFileDialog { Filter = "皮肤图片 (*.png)|*.png" };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var src = new System.Windows.Media.Imaging.BitmapImage(new Uri(dlg.FileName));
                var converted = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                int w = converted.PixelWidth, h = converted.PixelHeight;
                var tmp = new byte[w * h * 4];
                converted.CopyPixels(tmp, w * 4, 0);
                Array.Clear(pixels, 0, pixels.Length);
                for (int y = 0; y < Math.Min(64, h); y++)
                    for (int x = 0; x < Math.Min(64, w); x++)
                    {
                        int si = (y * w + x) * 4, di = (y * 64 + x) * 4;
                        pixels[di] = tmp[si]; pixels[di + 1] = tmp[si + 1]; pixels[di + 2] = tmp[si + 2]; pixels[di + 3] = tmp[si + 3];
                    }
                Flush();
            }
            catch (Exception ex) { MessageBox.Show(win, "导入失败：" + ex.Message); }
        };

        var save = new Button { Content = "保存为 PNG" };
        save.Click += (_, __) =>
        {
            var dlg = new SaveFileDialog { Filter = "PNG 图片 (*.png)|*.png", FileName = "skin.png" };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(dlg.FileName);
                encoder.Save(fs);
                Log("皮肤已保存：" + dlg.FileName);
                MessageBox.Show(win, "已保存：" + dlg.FileName);
            }
            catch (Exception ex) { MessageBox.Show(win, "保存失败：" + ex.Message); }
        };

        // 打开时先给一个基础人物（按 64×64 标准 UV 分区铺色），再让人物往上画。
        PaintBaseSkin(pixels);
        Flush();

        var reset = new Button { Content = "重置为默认人物", Margin = new Thickness(0, 0, 8, 0) };
        reset.Click += (_, __) => { Array.Clear(pixels, 0, pixels.Length); PaintBaseSkin(pixels); Flush(); };

        var clear = new Button { Content = "清空" };
        clear.Click += (_, __) => { Array.Clear(pixels, 0, pixels.Length); Flush(); };

        var tools = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        tools.Children.Add(import); tools.Children.Add(save); tools.Children.Add(reset); tools.Children.Add(clear);

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock { Text = "皮肤编辑器", FontSize = 22, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "已经给你放好一个基础人物：左键涂色、右键擦除，先改头发/衣服颜色也可以。",
            Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0, 6, 0, 12)
        });
        root.Children.Add(image);
        root.Children.Add(palette);
        root.Children.Add(tools);
        win.Content = new ScrollViewer { Content = root };
        win.ShowDialog();
    }

    private void CrashAnalyze_Click(object sender, RoutedEventArgs e)
    {
        string id = SelectedVersionId();
        string gameDir = string.IsNullOrWhiteSpace(id) ? _gameDir : GameDirForVersion(id);
        var candidates = new List<string>();
        try
        {
            string crashDir = Path.Combine(gameDir, "crash-reports");
            if (Directory.Exists(crashDir)) candidates.AddRange(Directory.GetFiles(crashDir, "*.txt").OrderByDescending(File.GetLastWriteTime).Take(1));
            string latest = Path.Combine(gameDir, "logs", "latest.log");
            if (File.Exists(latest)) candidates.Add(latest);
        }
        catch (Exception __ex) { ErrorLog.Swallowed(__ex); }
        if (candidates.Count == 0)
        {
            MessageBox.Show($"没有找到崩溃报告或日志。\n\n查找位置：{gameDir}\n\n先启动一次游戏，崩了之后再点这里。", "没有可分析的日志");
            return;
        }

        string file = candidates[0];
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception ex) { MessageBox.Show("读取日志失败：" + ex.Message); return; }

        var findings = new List<string>();
        void Hit(string pattern, string verdict) { if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase)) findings.Add(verdict); }

        Hit("OutOfMemoryError", "内存不够：把「内存」调大一些（比如从 4096 提到 6144），或减少模组数量。");
        Hit("UnsupportedClassVersionError", "Java 版本不匹配：这个版本要求的 Java 和你当前用的不一致，换对应主版本的 Java。");
        Hit("java.lang.NoSuchMethodError", "模组或加载器版本不兼容：检查模组是否对应当前 Minecraft 与加载器版本。");
        Hit("ModResolutionException", "模组依赖缺失或冲突：按崩溃报告里点名的模组补齐依赖或删掉冲突项。");
        Hit("Duplicate mods", "装了重复的模组（同一个模组两个文件），删掉多余的那个。");
        Hit("Mixin apply failed", "模组注入失败：通常是模组版本与该加载器不匹配，更新或移除最近装的模组。");
        Hit("GLFW error", "显卡/驱动问题：更新显卡驱动，或试着关掉光影。");
        Hit("The game crashed whilst", "游戏崩溃：详见报告里的 “Description” 一行。");

        string tail = TailText(text, 1200);
        string body = findings.Count > 0
            ? "可能原因：\n" + string.Join("\n", findings.Distinct().Select((f, i) => $"{i + 1}. {f}"))
            : "没有匹配到常见错误特征，先看下面报告的结尾部分。";
        MessageBox.Show($"{body}\n\n—— 日志：{Path.GetFileName(file)} ——\n{tail}", "崩溃分析", MessageBoxButton.OK, MessageBoxImage.Information);
        Log($"崩溃分析：{Path.GetFileName(file)}，命中 {findings.Count} 条特征。");
    }
}
