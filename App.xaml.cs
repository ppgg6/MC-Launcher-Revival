using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace MC_Launcher_Revival;

public partial class App : Application
{
    private static readonly object LogLock = new();
    private const long MaxLogBytes = 5 * 1024 * 1024;   // 单日志文件 5 MB 以上就滚动
    private const string SingleInstanceName = @"Local\XLauncher-single-instance";
    private Mutex? _instanceMutex;
    private bool _ownsMutex;

    internal static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XLauncher", "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 单实例：同一个 Windows 会话里只允许开一个启动器，避免两个进程抢同一个游戏目录。
        try
        {
            _instanceMutex = new Mutex(false, SingleInstanceName);
            try { _ownsMutex = _instanceMutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { _ownsMutex = true; }   // 上一个进程崩溃留下的锁，算拿到
            if (!_ownsMutex)
            {
                MessageBox.Show("X 启动器已经在运行了。\n\n先到任务栏把已经开着的那个窗口关掉，再开新的。", "X 启动器");
                Shutdown();
                return;
            }
        }
        catch (Exception ex)
        {
            WriteLogLine("单实例锁初始化失败（继续启动）：" + ex.Message);
        }

        // 上次自动更新留下的旧版备份，正常启动后清掉。
        try
        {
            string? exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (exe != null && File.Exists(exe + ".old")) File.Delete(exe + ".old");
        }
        catch (Exception ex) { DebugIgnore(ex); }

        CleanupOldLogs();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteLogLine("未处理异常：" + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteLogLine("未观察的任务异常：" + args.Exception);
            args.SetObserved();
        };
        WriteLogLine("X 启动器启动，版本 " + typeof(App).Assembly.GetName().Version);

        // 不再用 App.xaml 的 StartupUri：先过单实例检查，再手工创建主窗口。
        var window = new MainWindow();
        this.MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_instanceMutex != null)
            {
                if (_ownsMutex) _instanceMutex.ReleaseMutex();
                _instanceMutex.Dispose();
            }
        }
        catch (Exception ex) { DebugIgnore(ex); }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteLogLine("界面线程异常：" + e.Exception);
        MessageBox.Show(
            "启动器遇到一个未处理的错误，详细信息已写入日志：\n" + LogDirectory + "\n\n" + e.Exception.Message,
            "X 启动器错误", MessageBoxButton.OK, MessageBoxImage.Error);
        // 启动器以文件操作和网络请求为主，单次异常后继续运行比直接闪退对用户更友好。
        e.Handled = true;
    }

    /// <summary>把一行日志追加到 %AppData%/XLauncher/logs/launcher-yyyyMMdd.log；单文件超 5 MB 滚成 .1，失败时静默忽略。</summary>
    internal static void WriteLogLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(LogDirectory);
                string path = Path.Combine(LogDirectory, $"launcher-{DateTime.Now:yyyyMMdd}.log");
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        string rolled = path + ".1";
                        try { if (File.Exists(rolled)) File.Delete(rolled); } catch { }
                        try { File.Move(path, rolled, true); } catch { }
                    }
                }
                catch { }
                File.AppendAllText(
                    path,
                    $"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写不进去不能影响启动器本身。
        }
    }

    /// <summary>启动时清一次旧日志：删掉 14 天前的 launcher-* 文件。</summary>
    private static void CleanupOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogDirectory)) return;
            DateTime cutoff = DateTime.Now.AddDays(-14);
            foreach (string file in Directory.GetFiles(LogDirectory, "launcher-*"))
            {
                try { if (File.GetLastWriteTime(file) < cutoff) File.Delete(file); } catch { }
            }
        }
        catch (Exception ex) { DebugIgnore(ex); }
    }

    /// <summary>日志系统自身不能调用 WriteLogLine（会递归），退而写到调试输出。</summary>
    private static void DebugIgnore(Exception ex, [System.Runtime.CompilerServices.CallerMemberName] string member = "")
        => System.Diagnostics.Debug.WriteLine($"[XLauncher 忽略异常] {member}: {ex.GetType().Name}: {ex.Message}");
}
