using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace YogaITS.Tray.Services.Touch;

internal static class TouchDevices
{
    private const uint PresentHid = 0x101; // CM_GETIDLIST_FILTER_PRESENT | ENUMERATOR
    private const uint BufferSmall = 0x1A, MissingValue = 0x25;
    private const uint HardwareIds = 2, CompatibleIds = 3, Capabilities = 0x10,
        RemovalPolicy = 0x20, LocationPaths = 0x24;

    internal static TouchTarget Probe(TouchKind kind)
    {
        List<(string Id, uint Node)> candidates = [];
        bool ambiguous = false;
        foreach (string id in PresentIds())
        {
            if (!id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)) continue;
            Check(CM_Locate_DevNodeW(out uint node, id, 0), nameof(CM_Locate_DevNodeW));
            var ids = Strings(node, HardwareIds).Concat(Strings(node, CompatibleIds));
            if (!Matches(ids, kind)) continue;
            Check(CM_Get_Parent(out uint parent, node, 0), nameof(CM_Get_Parent));
            var name = new StringBuilder(256);
            Check(CM_Get_Device_IDW(parent, name, name.Capacity, 0), nameof(CM_Get_Device_IDW));
            string bus = name.ToString().Split('\\')[0].ToUpperInvariant();
            bool external = bus is "USB" or "BTHENUM" or "BTHLEDEVICE" or "BTH";
            bool integrated = !external && Fixed(node) && Fixed(parent) &&
                InternalPath(bus, Strings(node, LocationPaths).Concat(Strings(parent, LocationPaths)));
            Trace.WriteLine($"{kind} candidate={id}, parent={bus}, integrated={integrated}, external={external}");
            if (integrated) candidates.Add((id, node));
            // The system pad shortcut is global. Never toggle it with another pad attached.
            else if (!external || kind == TouchKind.Pad) ambiguous = true;
        }

        if (ambiguous || candidates.Count > 1)
            return new(TouchState.Unavailable("无法唯一确认内置设备，已暂停操作。"));
        if (candidates.Count == 0) return new(TouchState.Missing);

        var (instance, devInst) = candidates[0];
        Check(CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0), nameof(CM_Get_DevNode_Status));
        var state = Decode(status, problem);
        if (state.Enabled is null) return new(state);
        if (kind == TouchKind.Pad)
        {
            if (state.Enabled == false)
                return new(TouchState.Unavailable("设备管理器已禁用触摸板，请先在那里启用。"));
            return new(PrecisionTouchpad.Read(), instance, PrecisionTouchpad.Set);
        }
        return new(state, instance, enable =>
        {
            uint result = enable ? CM_Enable_DevNode(devInst, 0) : CM_Disable_DevNode(devInst, 8); // CM_DISABLE_PERSIST
            string api = enable ? nameof(CM_Enable_DevNode) : nameof(CM_Disable_DevNode);
            Trace.WriteLine($"{api} result=0x{result:X}");
            Check(result, api);
        });
    }

    internal static bool Matches(IEnumerable<string> ids, TouchKind kind)
    {
        string usage = kind == TouchKind.Pad ? "UP:000D_U:0005" : "UP:000D_U:0004";
        bool found = false;
        foreach (string id in ids)
        {
            int start = id.IndexOf("UP:", StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            if (start == 0 || id[start - 1] is not ('_' or '&') ||
                !id[start..].Equals(usage, StringComparison.OrdinalIgnoreCase)) return false;
            found = true;
        }
        return found;
    }

    internal static bool InternalPath(string bus, IEnumerable<string> paths) =>
        bus is "ACPI" or "PCI" && paths.Any(path =>
            path.StartsWith("ACPI(", StringComparison.OrdinalIgnoreCase) &&
            (bus == "ACPI" || path.Contains("#ACPI(THC", StringComparison.OrdinalIgnoreCase)));

    internal static TouchState Decode(uint status, uint problem)
    {
        if ((status & 0x400) != 0) // DN_HAS_PROBLEM
            return problem == 22 ? new(true, false) : TouchState.Unavailable($"设备故障（代码 {problem}）。");
        return (status & 8) != 0 && problem == 0 ? new(true, true) : TouchState.Unavailable("设备尚未就绪。");
    }

    private static bool Fixed(uint node) =>
        Number(node, Capabilities) is uint caps && (caps & 0xE) == 0 && Number(node, RemovalPolicy) == 1;

    private static string[] PresentIds()
    {
        for (int i = 0; i < 3; i++)
        {
            Check(CM_Get_Device_ID_List_SizeW(out uint length, "HID", PresentHid), nameof(CM_Get_Device_ID_List_SizeW));
            var buffer = new char[length];
            uint result = CM_Get_Device_ID_ListW("HID", buffer, length, PresentHid);
            if (result == BufferSmall) continue;
            Check(result, nameof(CM_Get_Device_ID_ListW));
            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        throw new InvalidOperationException("设备列表正在变化，请稍后重试。");
    }

    private static uint? Number(uint node, uint property) =>
        Property(node, property, 4) is { Length: 4 } data ? BitConverter.ToUInt32(data) : null;

    private static string[] Strings(uint node, uint property) =>
        Encoding.Unicode.GetString(Property(node, property, 7)).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static byte[] Property(uint node, uint property, uint type)
    {
        uint length = 512;
        for (int i = 0; i < 3; i++)
        {
            byte[] buffer = new byte[length];
            uint result = CM_Get_DevNode_Registry_PropertyW(node, property, out uint actualType, buffer, ref length, 0);
            if (result == MissingValue) return [];
            if (result == BufferSmall) continue;
            Check(result, nameof(CM_Get_DevNode_Registry_PropertyW));
            if (type != actualType) throw new InvalidOperationException("无法识别设备属性。");
            return buffer[..(int)length];
        }
        throw new InvalidOperationException("设备属性正在变化，请稍后重试。");
    }

    internal static void Check(uint result, string api)
    {
        if (result == 0) return;
        string reason = result switch
        {
            0x33 => "权限不足",
            0x0D or 0x24 => "设备已断开",
            _ => "设备操作失败"
        };
        throw new InvalidOperationException($"{reason}（{api}，0x{result:X}）。");
    }

    private const string Cfg = "cfgmgr32.dll";
    [DllImport(Cfg, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] ids, uint length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport(Cfg)]
    private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, int length, uint flags);
    [DllImport(Cfg)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type,
        [Out] byte[] value, ref uint length, uint flags);
    [DllImport(Cfg)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport(Cfg)]
    private static extern uint CM_Disable_DevNode(uint node, uint flags);
    [DllImport(Cfg)]
    private static extern uint CM_Enable_DevNode(uint node, uint flags);
}
