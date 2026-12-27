using System.Text;
using System.Diagnostics;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Logging;
namespace neo_bpsys_wpf;
public partial class App
{
    /// <summary>立即应用日志级别。</summary>
    public static void ApplyLogLevel(AppLogLevel logLevel) => FileLoggerProvider.SetLevel(GetEffectiveLogLevel(logLevel));
    /// <summary>获取当前构建实际使用的日志级别。</summary>
    public static AppLogLevel GetEffectiveLogLevel(AppLogLevel configuredLevel)
    {
#if DEBUG || PREVIEW
        return AppLogLevel.Information;
#else
        return configuredLevel;
#endif
    }
    /// <summary>当前构建是否允许调整日志级别。</summary>
    public static bool IsLogLevelUserConfigurable
    {
        get
        {
#if DEBUG || PREVIEW
            return false;
#else
            return true;
#endif
        }
    }
    /// <summary>以管理员权限重新启动当前程序。</summary>
    public void RestartAsAdmin()
    {
        var startInfo = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Executable path is unavailable."))
        {
            UseShellExecute = true, Verb = "runas",
            Arguments = string.Join(' ', Environment.GetCommandLineArgs().Skip(1).Select(QuoteArgument))
        };
        Process.Start(startInfo);
        Shutdown();
    }
    private static string QuoteArgument(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return arg;

        var builder = new StringBuilder(arg.Length + 2);
        builder.Append('"');
        var backslashes = 0;
        foreach (var character in arg)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(character);
            }

            backslashes = 0;
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }
}
