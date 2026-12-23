namespace YogaITS.Tray.Services.Projection;

internal sealed class ProjectionService : SerializedFeatureService
{
    private readonly Func<List<string>, string, ProjectionMode?> _read;
    private readonly Action<ProjectionMode, List<string>> _apply;
    private volatile ProjectionMode _current;
    public ProjectionMode? Current => _current switch { 0 => null, var mode => mode };

    public ProjectionService() : this(DisplayConfiguration.ReadCurrentMode, DisplayConfiguration.Apply) { }

    internal ProjectionService(Func<List<string>, string, ProjectionMode?> read, Action<ProjectionMode, List<string>> apply)
    {
        _read = read;
        _apply = apply;
    }

    public Task RefreshAsync() => RefreshAsyncCore(() =>
    {
        _current = ReadOrUnknown([], "刷新");
        return Task.CompletedTask;
    });

    private ProjectionMode ReadOrUnknown(List<string> results, string stage)
    {
        try { return _read(results, stage) ?? default; }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return default;
        }
    }

    public Task SetAsync(ProjectionMode target) => RunAsync(async () =>
    {
        if (!Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(target));
        List<string> results = [];
        ProjectionMode? actual = null;
        try
        {
            actual = _read(results, "切换前");
            if (actual == target) return;
            try { _apply(target, results); }
            catch
            {
                // Keep the original SET error even if the recovery query also fails.
                actual = ReadOrUnknown(results, "切换失败后");
                throw;
            }

            actual = null;
            if (!await ReadbackPolicy.VerifyAsync(() => (actual = _read(results, "切换后")) == target).ConfigureAwait(false))
                throw new InvalidOperationException("Windows 未确认目标投影模式，请检查显示器连接和支持的模式。");
        }
        finally
        {
            // Other panels may re-render during SET. Publish only the final readback.
            _current = actual ?? default;
        }
    });
}
