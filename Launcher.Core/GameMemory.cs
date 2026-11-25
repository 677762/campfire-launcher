using System.Runtime.InteropServices;

namespace Campfire;

public static class GameMemory
{
    public const int MinMiB = 1536;
    public const int MaxMiB = 12288;

    public static int LimitMiB(GameInstance instance, string gamePath)
    {
        if (instance.MaxMemoryMiB is >= MinMiB and <= MaxMiB)
            return instance.MaxMemoryMiB.Value;

        var mods = Path.Combine(gamePath, "mods");
        int modCount = instance.LoaderDisplay is not null && Directory.Exists(mods)
            ? Directory.EnumerateFiles(mods, "*.jar").Take(128).Count()
            : 0;
        return RecommendMiB(instance.Version, modCount, AvailableMiB());
    }

    internal static int RecommendMiB(string version, int modCount, int availableMiB)
    {
        bool modern = Version.TryParse(version, out var parsed) && parsed >= new Version(1, 21);
        int minimum = modern ? 2048 : MinMiB;
        int target = (modern ? 2560 : 2048) + Math.Min(modCount, 128) * 16;
        int budget = availableMiB > 0 ? Math.Max(minimum, availableMiB / 2) : target;
        return Math.Min(target, budget) / 256 * 256;
    }

    private static int AvailableMiB()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory)) return 0;
        return (int)Math.Min((ulong)int.MaxValue, memory.AvailablePhysical / (1024 * 1024));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}