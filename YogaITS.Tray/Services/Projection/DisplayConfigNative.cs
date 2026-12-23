using System.Runtime.InteropServices;

namespace YogaITS.Tray.Services.Projection;

internal enum ProjectionMode : uint
{
    Internal = 0x1,
    Clone = 0x2,
    Extend = 0x4,
    External = 0x8
}

[Flags]
internal enum DisplayQueryFlags : uint
{
    OnlyActivePaths = 0x2,
    DatabaseCurrent = 0x4,
    VirtualModeAware = 0x10
}

internal enum OutputTechnology : uint
{
    Lvds = 6,
    DisplayPortEmbedded = 11,
    UdiEmbedded = 13,
    Internal = 0x80000000,
    Other = 0xFFFFFFFF
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct AdapterLuid(uint LowPart, int HighPart);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct DesktopPosition(int X, int Y);

[StructLayout(LayoutKind.Sequential)]
internal struct PathSourceInfo
{
    public AdapterLuid Adapter;
    public uint Id;
    public uint ModeIndex;
    public uint StatusFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PathTargetInfo
{
    public AdapterLuid Adapter;
    public uint Id;
    public uint ModeIndex;
    public OutputTechnology Technology;
    public uint Rotation;
    public uint Scaling;
    public uint RefreshRateNumerator;
    public uint RefreshRateDenominator;
    public uint ScanlineOrdering;
    public int Available;
    public uint StatusFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DisplayPathInfo
{
    public PathSourceInfo Source;
    public PathTargetInfo Target;
    public uint Flags;
}

// DISPLAYCONFIG_MODE_INFO's union is 48 bytes. Only the source-mode position is used.
[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct DisplayModeInfo
{
    [FieldOffset(0)] public uint InfoType;
    [FieldOffset(4)] public uint Id;
    [FieldOffset(8)] public AdapterLuid Adapter;
    [FieldOffset(28)] public DesktopPosition Position;
}

internal static class DisplayConfigNative
{
    internal const uint ApplyTopology = 0x80;
    internal const uint ActivePath = 0x1;
    internal const uint VirtualModePath = 0x8;
    internal const uint ForcedTargetAvailability = 0x1C;
    internal const uint SourceModeInfoType = 1;
    internal const int ErrorInsufficientBuffer = 122;

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern int GetDisplayConfigBufferSizes(
        DisplayQueryFlags flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern unsafe int QueryDisplayConfig(
        DisplayQueryFlags flags, ref uint pathCount, [Out] DisplayPathInfo[] paths,
        ref uint modeCount, [Out] DisplayModeInfo[] modes, ProjectionMode* topology);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern int SetDisplayConfig(
        uint pathCount, nint paths, uint modeCount, nint modes, uint flags);
}
