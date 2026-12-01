using System.ComponentModel;
using System.ServiceProcess;

namespace YogaITS.Tray.Services;

internal static class LenovoHotkeyService
{
    private const string Name = "LenovoFnAndFunctionKeys";
    private static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim RestartGate = new(1, 1);

    public static async Task RestartAsync()
    {
        if (!await RestartGate.WaitAsync(0).ConfigureAwait(false))
            throw new InvalidOperationException("联想热键服务正在重启。");
        try { await Task.Run(Restart).ConfigureAwait(false); }
        finally { RestartGate.Release(); }
    }

    private static void Restart()
    {
        using var service = new ServiceController(Name);
        try
        {
            if (service.StartType == ServiceStartMode.Disabled)
                throw new InvalidOperationException("联想热键服务已禁用。");

            switch (service.Status)
            {
                case ServiceControllerStatus.StartPending:
                case ServiceControllerStatus.ContinuePending:
                    service.WaitForStatus(ServiceControllerStatus.Running, StateTimeout);
                    break;
                case ServiceControllerStatus.PausePending:
                    service.WaitForStatus(ServiceControllerStatus.Paused, StateTimeout);
                    break;
            }

            if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
                service.Stop(stopDependentServices: false);
            service.WaitForStatus(ServiceControllerStatus.Stopped, StateTimeout);
            try { service.Start(); }
            catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1056 }) { }
            service.WaitForStatus(ServiceControllerStatus.Running, StateTimeout);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            throw new InvalidOperationException("当前系统未安装联想热键服务。", ex);
        }
        catch (System.ServiceProcess.TimeoutException ex)
        {
            throw new InvalidOperationException("等待联想热键服务切换状态超时，请稍后重试。", ex);
        }
    }
}
