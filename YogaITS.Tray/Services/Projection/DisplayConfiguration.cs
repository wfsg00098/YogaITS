using System.ComponentModel;
using static YogaITS.Tray.Services.Projection.DisplayConfigNative;

namespace YogaITS.Tray.Services.Projection;

internal static class DisplayConfiguration
{
    internal static ProjectionMode? ReadCurrentMode(List<string> apiResults, string stage)
    {
        DisplayTopology active = QueryTopology(DisplayQueryFlags.OnlyActivePaths, apiResults, stage);
        DisplayTopology? stored = null;
        try
        {
            stored = QueryTopology(DisplayQueryFlags.DatabaseCurrent, apiResults, stage);
        }
        catch (Win32Exception error)
        {
            apiResults.Add($"{stage}/DatabaseCurrent 查询异常={error.Message}");
        }

        return active.Classify(stored);
    }

    internal static void Apply(ProjectionMode target, List<string> apiResults)
    {
        uint flags = ApplyTopology | (uint)target;
        int result = SetDisplayConfig(0, 0, 0, 0, flags);
        apiResults.Add($"SetDisplayConfig(0x{flags:X})={result}");
        ThrowOnError(result, nameof(SetDisplayConfig));
    }

    private static unsafe DisplayTopology QueryTopology(
        DisplayQueryFlags kind, List<string> apiResults, string stage)
    {
        const int maxAttempts = 5;
        DisplayQueryFlags flags = kind | DisplayQueryFlags.VirtualModeAware;
        string context = $"{stage}/{kind}";

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            int result = GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount);
            apiResults.Add($"{context} GetDisplayConfigBufferSizes={result}");
            if (result == ErrorInsufficientBuffer)
            {
                continue;
            }

            ThrowOnError(result, nameof(GetDisplayConfigBufferSizes));

            // QueryDisplayConfig requires non-null buffer pointers, even for an empty snapshot.
            var paths = new DisplayPathInfo[Math.Max(pathCount, 1)];
            var modes = new DisplayModeInfo[Math.Max(modeCount, 1)];
            ProjectionMode topology = default;
            result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes,
                kind == DisplayQueryFlags.DatabaseCurrent ? &topology : null);
            apiResults.Add($"{context} QueryDisplayConfig={result}");
            if (result == ErrorInsufficientBuffer)
            {
                continue;
            }

            ThrowOnError(result, nameof(QueryDisplayConfig));
            return ReadPaths(paths.AsSpan(0, (int)pathCount), modes.AsSpan(0, (int)modeCount), topology);
        }

        throw new Win32Exception(ErrorInsufficientBuffer, "显示配置正在变化，未能读取稳定的显示拓扑。");
    }

    private static DisplayTopology ReadPaths(ReadOnlySpan<DisplayPathInfo> paths,
        ReadOnlySpan<DisplayModeInfo> modes, ProjectionMode topology)
    {
        var displays = new List<DisplayPath>(paths.Length);
        foreach (ref readonly DisplayPathInfo path in paths)
        {
            if ((path.Flags & ActivePath) == 0 ||
                (path.Target.Available == 0 && (path.Target.StatusFlags & ForcedTargetAvailability) == 0))
            {
                continue;
            }

            bool virtualMode = (path.Flags & VirtualModePath) != 0;
            uint index = virtualMode ? path.Source.ModeIndex >> 16 : path.Source.ModeIndex;
            DesktopPosition? position = null;
            if (index < modes.Length && (!virtualMode || index != ushort.MaxValue))
            {
                ref readonly DisplayModeInfo mode = ref modes[(int)index];
                if (mode.InfoType == SourceModeInfoType && mode.Adapter == path.Source.Adapter
                    && mode.Id == path.Source.Id)
                {
                    position = mode.Position;
                }
            }

            displays.Add(new DisplayPath(new DisplayEndpoint(path.Target.Adapter, path.Target.Id),
                new DisplayEndpoint(path.Source.Adapter, path.Source.Id), path.Target.Technology,
                position, virtualMode));
        }

        return new DisplayTopology(displays.ToArray(), topology);
    }

    private static void ThrowOnError(int result, string api)
    {
        if (result != 0)
        {
            throw new Win32Exception(result, $"{api} ({result}) {new Win32Exception(result).Message}");
        }
    }
}
