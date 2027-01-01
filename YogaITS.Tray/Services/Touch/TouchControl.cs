using System.Diagnostics;

namespace YogaITS.Tray.Services.Touch;

internal enum TouchKind { Pad, Screen }

internal sealed record TouchState(bool Present, bool? Enabled, string Detail = "")
{
    public static readonly TouchState Missing = new(false, null);
    public static TouchState Unavailable(string reason) => new(true, null, reason);
}

// A write is bound to a freshly inspected collection and never to an ID supplied by the UI.
internal sealed record TouchTarget(TouchState State, string? Id = null, Action<bool>? Apply = null);

internal sealed class TouchControl : SerializedFeatureService
{
    private readonly Func<TouchTarget> _probe;
    public TouchState State { get; private set; } = TouchState.Missing;
    public string Label { get; }
    private int _pending;
    public bool Busy => Volatile.Read(ref _pending) != 0 || !IsResponsive;

    public TouchControl(TouchKind kind, Func<TouchTarget>? probe = null)
    {
        Label = kind == TouchKind.Pad ? "触摸板" : "触控屏";
        _probe = probe ?? (() => TouchDevices.Probe(kind));
    }

    private TouchTarget Read()
    {
        try { return _probe(); }
        catch (Exception error)
        {
            Trace.WriteLine($"{Label} probe: {error}");
            return new(TouchState.Unavailable(error.Message));
        }
    }

    public Task RefreshAsync() => RefreshAsyncCore(() =>
    {
        State = Read().State;
        return Task.CompletedTask;
    });

    public async Task SetAsync(bool enable)
    {
        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return;
        NotifyChanged();
        try
        {
            await RunAsync(async () =>
            {
                var target = Read();
                State = target.State;
                if (!State.Present) throw new InvalidOperationException("设备已断开。");
                if (State.Enabled == enable) return;
                if (State.Enabled is null || target.Apply is null)
                    throw new InvalidOperationException(State.Detail);
                try { target.Apply(enable); }
                catch
                {
                    State = Read().State;
                    Trace.WriteLine($"{Label} failed, readback={State}");
                    throw;
                }

                TouchTarget actual = target;
                bool confirmed = await ReadbackPolicy.VerifyAsync(() =>
                {
                    actual = Read();
                    Trace.WriteLine($"{Label} target={enable}, readback={actual.State}");
                    return actual.Id == target.Id && actual.State.Enabled == enable;
                }).ConfigureAwait(false);
                State = actual.State;
                if (confirmed) return;
                throw new InvalidOperationException(!State.Present ? "设备已断开。" :
                    State.Enabled is null ? State.Detail : actual.Id != target.Id ? "设备已更换，请重试。" :
                    "设置未生效，已显示当前状态。");
            }).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _pending, 0);
            NotifyChanged();
        }
    }
}
