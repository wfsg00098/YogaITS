using System.ComponentModel;
using YogaITS.Tray.Services.Projection;

internal static class ProjectionChecks
{
    public static async Task<int> RunAsync()
    {
        int count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            count++;
        }

        DisplayPath panel = new(new(default, 1), new(default, 1), OutputTechnology.Internal, new(0, 0), true);
        var monitor = panel with { Target = new(default, 2), Technology = (OutputTechnology)5 };
        var virtualClone = monitor with { Source = new(default, 2) };
        ProjectionMode? Pair(DisplayPath second) => new DisplayTopology([panel, second], default).Classify(null);
        Check(new DisplayTopology([], default).Classify(null) is null, "Unknown topology stays unselected.");
        Check(new DisplayTopology([panel], default).Classify(null) == ProjectionMode.Internal, "Embedded panel");
        Check(new DisplayTopology([monitor], default).Classify(new([panel], ProjectionMode.Internal))
            == ProjectionMode.External, "Ignore stored topology for unrelated targets.");
        Check(Pair(monitor) == ProjectionMode.Clone, "Shared physical source");
        Check(Pair(virtualClone) == ProjectionMode.Clone, "Virtual sources at the same origin");
        Check(Pair(virtualClone with { Position = new(-1920, 0) }) == ProjectionMode.Extend, "Extended desktop");
        Check(Pair(virtualClone with { Position = null }) is null, "Incomplete virtual display data");

        int writes = 0;
        var actual = ProjectionMode.Extend;
        await using var service = new ProjectionService((_, _) => actual, (mode, _) =>
        {
            writes++;
            if (mode == ProjectionMode.External) throw new Win32Exception(87);
            actual = mode;
        });
        await service.RefreshAsync();
        actual = ProjectionMode.Clone;
        await service.SetAsync(ProjectionMode.Clone);
        Check(writes == 0 && service.Current == actual, "Re-read after an external mode change before SET.");
        await service.SetAsync(ProjectionMode.Internal);
        Check(writes == 1 && service.Current == ProjectionMode.Internal, "Confirm SET by readback.");
        try
        {
            await service.SetAsync(ProjectionMode.External);
            throw new InvalidOperationException("SET failure must be reported.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 87)
        {
            Check(writes == 2 && service.Current == ProjectionMode.Internal, "Re-read on failed SET.");
        }
        return count;
    }
}
