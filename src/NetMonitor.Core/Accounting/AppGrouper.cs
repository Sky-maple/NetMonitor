using NetMonitor.Core.Models;

namespace NetMonitor.Core.Accounting;

/// <summary>
/// 按程序（镜像路径）把进程实例合并成"软件"。
/// <para>
/// Windows 里 chrome.exe / msedge.exe 常有十几个实例，按 PID 建规则会重复十几条；
/// NetLimiter 等成熟工具按程序路径建规则，本项目采用同样口径：
/// 同一路径的流量相加、进程数记录为实例数，控制规则只作用于路径一条。
/// </para>
/// <para>
/// 路径比较用 OrdinalIgnoreCase（Windows 文件系统大小写不敏感）。
/// 没有路径的进程跳过——无法给它创建可靠的防火墙程序规则。
/// </para>
/// </summary>
public static class AppGrouper
{
    public static IReadOnlyList<AppGroup> Build(IEnumerable<ProcessSnapshot> processes)
    {
        var groups = new Dictionary<string, MutableGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (ProcessSnapshot process in processes)
        {
            if (string.IsNullOrWhiteSpace(process.ImagePath))
            {
                continue;
            }

            if (!groups.TryGetValue(process.ImagePath, out MutableGroup? group))
            {
                group = new MutableGroup(process.ImagePath, process.DisplayName, process.Name, process.IsSystem);
                groups.Add(process.ImagePath, group);
            }

            group.Instances++;
            group.UploadBytesPerSecond += process.UploadBytesPerSecond;
            group.DownloadBytesPerSecond += process.DownloadBytesPerSecond;
            group.UploadBytes += process.UploadBytes;
            group.DownloadBytes += process.DownloadBytes;
        }

        var result = new List<AppGroup>(groups.Count);
        foreach (MutableGroup group in groups.Values)
        {
            result.Add(group.ToImmutable());
        }

        return result;
    }

    private sealed class MutableGroup
    {
        private readonly string _name;

        public MutableGroup(string imagePath, string displayName, string name, bool isSystem)
        {
            ImagePath = imagePath;
            DisplayName = displayName;
            _name = name;
            Category = AppCategorizer.Categorize(name, imagePath, isSystem);
            IsCritical = AppCategorizer.IsCritical(name, imagePath);
        }

        public string ImagePath { get; }

        public string DisplayName { get; }

        public AppCategory Category { get; }

        public bool IsCritical { get; }

        public int Instances { get; set; }

        public double UploadBytesPerSecond { get; set; }

        public double DownloadBytesPerSecond { get; set; }

        public long UploadBytes { get; set; }

        public long DownloadBytes { get; set; }

        public AppGroup ToImmutable() => new(
            ImagePath,
            DisplayName,
            _name,
            Category,
            IsCritical,
            Instances,
            UploadBytesPerSecond,
            DownloadBytesPerSecond,
            UploadBytes,
            DownloadBytes);
    }
}
