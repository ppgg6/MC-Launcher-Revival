using System.Runtime.CompilerServices;

namespace MC_Launcher_Revival;

/// <summary>
/// 统一记录“被忽略”的异常。以前到处都是空 catch { }，出了问题完全查不到；
/// 现在统一进日志文件（带成员名和行号），至少能追。
/// </summary>
internal static class ErrorLog
{
    public static void Swallowed(Exception? ex, [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        if (ex == null) return;
        try
        {
            App.WriteLogLine($"[忽略的异常] {member}@{line}: {ex.GetType().Name}: {ex.Message}");
        }
        catch
        {
            // 记录日志本身失败就算了，不能让错误日志再抛出新的异常。
        }
    }
}
