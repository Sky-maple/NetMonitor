using System.Diagnostics;

namespace NetMonitor.App.Services;

/// <summary>开机启动。用任务计划程序而不是注册表 Run 键——Run 键无法请求最高权限。</summary>
public interface IStartupService
{
    bool IsEnabled { get; }

    void Enable();

    void Disable();
}

public sealed class StartupTaskService : IStartupService
{
    private const string TaskName = "NetMonitor";

    public bool IsEnabled
    {
        get
        {
            (int code, string output) = Run("/Query", "/TN", TaskName);
            return code == 0 && output.Contains("NetMonitor", StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Enable()
    {
        string exe = Environment.ProcessPath ?? "NetMonitor.exe";
        (int code, string output) = Run(
            "/Create",
            "/TN", TaskName,
            "/TR", $"\"{exe}\"",
            "/SC", "ONLOGON",
            "/RL", "HIGHEST",
            "/F");

        if (code != 0)
        {
            throw new InvalidOperationException("创建开机启动任务失败：" + output.Trim());
        }
    }

    public void Disable()
    {
        (int code, string output) = Run("/Delete", "/TN", TaskName, "/F");
        if (code != 0 && !output.Contains("找不到", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("删除开机启动任务失败：" + output.Trim());
        }
    }

    private static (int Code, string Output) Run(params string[] arguments)
    {
        var psi = new ProcessStartInfo("schtasks.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (string argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 schtasks.exe");

        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(5000);
        return (process.ExitCode, output);
    }
}
