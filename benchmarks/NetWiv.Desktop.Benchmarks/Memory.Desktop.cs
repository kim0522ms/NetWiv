using System.Diagnostics;

internal static class BenchmarkMemory
{
    internal const string MetricSuffix = "private_bytes";
    internal static long ReadBytes()
    {
        if (OperatingSystem.IsLinux())
        {
            long kibibytes = 0;
            foreach (var line in File.ReadLines("/proc/self/smaps_rollup"))
            {
                if (!line.StartsWith("Private_Clean:", StringComparison.Ordinal) &&
                    !line.StartsWith("Private_Dirty:", StringComparison.Ordinal) &&
                    !line.StartsWith("Private_Hugetlb:", StringComparison.Ordinal)) continue;
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                kibibytes += long.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture);
            }
            return checked(kibibytes * 1024);
        }
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }
}
