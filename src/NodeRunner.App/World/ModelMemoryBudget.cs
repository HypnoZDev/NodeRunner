using System.Runtime.InteropServices;

namespace NodeRunner.App.World;

// How much video memory the map's models may take on this PC. A share of what Windows grants on the graphics card,
// lowered while the PC's memory runs short: the driver reserves room in the PC's memory (commit charge) for what is on
// the card, and a graphics chip without its own memory takes it from the PC's memory itself. Asked again every second,
// so it follows the other programs opened or closed meanwhile.
internal static class ModelMemoryBudget
{
    // Never less: the objects in view must still fit.
    public const long Minimum = 256L << 20;

    public readonly record struct PcMemory(long CommitLimit, long CommitFree, long PhysicalTotal, long PhysicalFree);

    // Room left to Windows and the other programs in the commit charge, and in the memory of a shared graphics chip.
    // Mostly fixed: on a big PC the other programs often reserve far more than they use, a share of the limit would
    // keep the models small with plenty of free memory.
    public static long CommitReserve(PcMemory memory) => Math.Max(2L << 30, memory.CommitLimit * 6 / 100);

    public static long PhysicalReserve(PcMemory memory) => Math.Max(1536L << 20, memory.PhysicalTotal / 5);

    // videoBudget: what Windows grants on the card (0: unknown); chosen: the size picked in the settings (0: automatic,
    // which then follows the PC's memory); modelBytes: what the models take now; sharedMemory: a graphics chip using the
    // PC's memory.
    public static long Compute(long videoBudget, long chosen, long modelBytes, PcMemory? memory, bool sharedMemory)
    {
        if (chosen > 0)
            return videoBudget > 0 ? Math.Min(chosen, videoBudget * 9 / 10) : chosen;
        long budget = videoBudget > 0 ? videoBudget * 7 / 10 : long.MaxValue;
        if (memory is { } pc)
        {
            budget = Math.Min(budget, modelBytes + pc.CommitFree - CommitReserve(pc));
            if (sharedMemory)
                budget = Math.Min(budget, modelBytes + pc.PhysicalFree - PhysicalReserve(pc));
        }
        return Math.Max(budget, Minimum);
    }

    public static PcMemory? Read()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
            return null;
        return new PcMemory((long)status.TotalPageFile, (long)status.AvailPageFile, (long)status.TotalPhys, (long)status.AvailPhys);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);
}
