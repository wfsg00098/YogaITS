using YogaITS.Tray.Services.Touch;

internal static class TouchChecks
{
    public static async Task<int> RunAsync()
    {
        int count = 0;
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            count++;
        }

        const string finger = "HID_DEVICE_UP:000D_U:0004";
        const string padId = "HID_DEVICE_UP:000D_U:0005";
        Check(TouchDevices.Matches([finger], TouchKind.Screen) &&
            TouchDevices.Matches([padId.ToLowerInvariant()], TouchKind.Pad), "Identify both digitizers.");
        foreach (string other in new[] { "HID_DEVICE_UP:000D_U:0001", "HID_DEVICE_UP:000D_U:0002",
            "HID_DEVICE_UP:0001_U:0002", "HID_DEVICE_UP:0001_U:0006", padId })
            Check(!TouchDevices.Matches([other], TouchKind.Screen) &&
                !TouchDevices.Matches([finger, other], TouchKind.Screen), "Exclude pen, mouse, keyboard and ambiguous collections.");
        Check(TouchDevices.InternalPath("ACPI", ["ACPI(_SB_)#ACPI(I2C0)"]) &&
            TouchDevices.InternalPath("PCI", ["ACPI(_SB_)#ACPI(THC0)"]), "Recognize internal digitizer paths.");
        Check(!TouchDevices.InternalPath("USB", ["ACPI(_SB_)#ACPI(THC0)"]) &&
            !TouchDevices.InternalPath("PCI", ["PCIROOT(0)#PCI(1234)"]), "Reject external or uncertain origin.");
        Check(TouchDevices.Decode(8, 0).Enabled == true && TouchDevices.Decode(0x400, 22).Enabled == false,
            "Cold-start discovery preserves disabled nodes.");
        Check(TouchDevices.Decode(0x400, 43).Enabled is null && TouchDevices.Decode(0, 22).Enabled is null,
            "A faulty or stopped node is not a disabled device.");
        Check(PrecisionTouchpad.Decode(13, 0) is { Enabled: true, Detail.Length: > 0 } &&
            PrecisionTouchpad.Decode(5, 0).Enabled == false, "Mouse suspension preserves the preference.");

        bool padOn = true, screenOn = true, missing = false, denied = false;
        int writes = 0;
        await using var pad = new TouchControl(TouchKind.Pad, () => new(new(true, padOn), "pad", value => padOn = value));
        await using var screen = new TouchControl(TouchKind.Screen, () => missing ? new(TouchState.Missing) :
            new(new(true, screenOn), "screen", value =>
            {
                writes++;
                if (denied) TouchDevices.Check(0x33, "CM_Disable_DevNode");
                screenOn = value;
            }));
        foreach (var (p, s) in new[] { (true,true), (false,true), (false,false), (true,false), (true,true) })
        {
            await pad.SetAsync(p);
            await screen.SetAsync(s);
            Check(pad.State.Enabled == p && screen.State.Enabled == s && padOn == p && screenOn == s, "Independent switches.");
        }
        Check(writes == 2, "Skip no-op requests.");
        screenOn = false;
        await screen.RefreshAsync();
        Check(screen.State.Enabled == false && writes == 2, "External changes are read-only.");
        await screen.SetAsync(true);
        denied = true;
        try { await screen.SetAsync(false); throw new Exception("Access denied was ignored."); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("权限不足") && screen.State.Enabled == true && !screen.Busy, "Restore real state on failure.");
        }
        missing = true;
        await screen.RefreshAsync();
        Check(!screen.State.Present, "Remove absent devices.");
        await using var failed = new TouchControl(TouchKind.Screen, () => throw new IOException("query failed"));
        await failed.RefreshAsync();
        Check(failed.State is { Present: true, Enabled: null }, "Query failure must not hide the control.");

        int toggles = 0;
        using var gate = new ManualResetEventSlim();
        await using var slow = new TouchControl(TouchKind.Pad, () => new(new(true, padOn), "pad", value =>
        {
            toggles++;
            gate.Wait(TimeSpan.FromSeconds(2));
            padOn = value;
        }));
        var first = slow.SetAsync(false);
        await slow.SetAsync(true);
        gate.Set();
        await first;
        Check(toggles == 1 && !slow.Busy && slow.State.Enabled == false, "Ignore repeated clicks while pending.");
        await using var unchanged = new TouchControl(TouchKind.Screen, () => new(new(true, true), "screen", _ => { }));
        try { await unchanged.SetAsync(false); throw new Exception("Unconfirmed change accepted."); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("未生效") && unchanged.State.Enabled == true, "Timeout preserves actual state.");
        }
        Console.WriteLine($"PASS: {count} touch control checks using simulated devices.");
        return count;
    }
}
