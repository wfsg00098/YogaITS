using YogaITS.Tray.UI.Animation;
using YogaITS.Tray.UI.Controls;
using YogaITS.Tray.UI.Shell;
using Microsoft.UI.Xaml.Controls;
using YogaITS.Tray.Services;
using YogaITS.Tray.Services.Hpd;
using YogaITS.Tray.Services.Color;
using YogaITS.Tray.Services.Elevoc;
using Microsoft.UI.Xaml;
using YogaITS.Tray.Services.KeyboardBacklight;
using YogaITS.Tray.Services.AlwaysOnUsb;
using YogaITS.Tray.Services.Touch;

namespace YogaITS.Tray.UI.Features;

internal sealed class FeaturePanels : IDisposable
{
    private readonly LenovoGpuWorkingModeService _gpu;
    private readonly FeatureCard _gpuCard = new("显卡工作模式");
    private readonly FeatureCard _projectionCard = new("投影切换");
    private readonly HpdService _hpd;
    private readonly FeatureCard _wakeCard = new("唤醒和睡眠");
    private readonly FeatureCard _videoCard = new("播放和暂停");
    private readonly ColorGamutService _color;
    private readonly FeatureCard _colorCard = new("色彩管理");
    private readonly ElevocService _audio;
    private readonly StackPanel _host;
    private readonly TrayMenuWindow _window;
    private readonly Dictionary<string, HardwareChoiceGroup> _choices = new(StringComparer.Ordinal);
    private readonly FeatureCard _micCard = new("麦克风降噪");
    private readonly FeatureCard _speakerCard = new("扬声器降噪");
    private readonly FeatureCard _voiceCard = new("声纹管理");
    private readonly KeyboardBacklightService _keyboardBacklight;
    private readonly FeatureCard _keyboardBacklightCard = new("键盘背光");
    private readonly TouchControl[] _touch;
    private readonly FeatureCard _touchCard = new("触摸控制");
    private readonly AlwaysOnUsbService _alwaysOnUsb;
    private readonly FeatureCard _alwaysOnUsbCard = new("Always-On USB");
    private bool _voiceStartPending;
    private bool _voiceWasRegistering;
    private int _voiceRemainingSeconds;
    private const string VoiceReadingExample = "朗读示例：小明经常在不同环境下参加在线会议，他发现使用麦克风降噪功能可以显著减少环境噪音的干扰，从而使他的语音更加清晰。与他一同参会的人都对小明的语音质量印象深刻，这不仅提高了会议的质量，还保护了小明的个人隐私。";
    private bool _closed;

    public FeaturePanels(TrayMenuWindow window, LenovoGpuWorkingModeService gpu, HpdService hpd, ColorGamutService color,
        ElevocService audio, KeyboardBacklightService keyboardBacklight, AlwaysOnUsbService alwaysOnUsb,
        TouchControl pad, TouchControl screen)
    {
        _gpu = gpu;
        _hpd = hpd;
        _color = color;
        _audio = audio;
        _keyboardBacklight = keyboardBacklight;
        _alwaysOnUsb = alwaysOnUsb;
        _touch = [pad, screen];
        _window = window;
        var host = window.AdditionalSections;
        _host = host;
        host.Children.Add(_gpuCard.View);
        host.Children.Add(_projectionCard.View);
        host.Children.Add(_wakeCard.View);
        host.Children.Add(_videoCard.View);
        host.Children.Add(_colorCard.View);
        host.Children.Add(_speakerCard.View);
        host.Children.Add(_micCard.View);
        host.Children.Add(_voiceCard.View);
        host.Children.Add(_keyboardBacklightCard.View);
        host.Children.Add(_alwaysOnUsbCard.View);
        host.Children.Add(_touchCard.View);
        Render();
    }

    public void Render()
    {
        if (_closed) return;
        SettingsMotion.Reposition(_host);
        var gpu = _gpu.Snapshot;
        _gpuCard.Update(gpu.Supported, body =>
        {
            var current = _gpu.Snapshot;
            var selected = current.PreferredMode;
            Choices(_gpuCard, body, "gpu", "显卡工作模式",
                [new("igpu", "集显模式", () => SelectGpuPreferenceAsync(GpuWorkingMode.IGPUOnly), current.CanSelectIGpu),
                 new("auto", "智能模式", () => SelectGpuPreferenceAsync(GpuWorkingMode.Auto), _gpu.AutoEventsAvailable),
                 new("dual", "双显模式", () => SelectGpuPreferenceAsync(GpuWorkingMode.Default))],
                selected switch { GpuWorkingMode.IGPUOnly => "igpu", GpuWorkingMode.Auto => "auto", _ => "dual" },
                gpu.Available && _gpu.IsResponsive, 3);
            _gpuCard.SetStatus(_gpu.StatusMessage);
        }, gpu.Available && _gpu.IsResponsive, unavailableMessage: _gpu.StatusMessage);
        RenderProjection();
        RenderHpd();
        RenderColor();
        RenderAudio();
        RenderKeyboardBacklight();
        RenderAlwaysOnUsb();
        RenderTouch();
    }

    internal void RenderProjection()
    {
        if (_closed) return;
        var projection = _window.Projection;
        _projectionCard.Update(true, body =>
        {
            Choices(_projectionCard, body, "projection", "投影切换", _window.ProjectionOptions(),
                projection.Current?.ToString(), projection.IsResponsive, 4);
            _projectionCard.SetStatus("");
        }, projection.IsResponsive);
    }

    private async Task SelectGpuPreferenceAsync(GpuWorkingMode mode)
    {
        try { await _gpu.SelectAsync(mode); }
        catch (GpuModeOperationException)
        {
            // The preference is saved; the status text follows confirmed actual mode.
        }
    }

    public void Dispose()
    {
        _closed = true;
        foreach (var choices in _choices.Values) choices.Dispose();
        _choices.Clear();
        foreach (var card in new[] { _gpuCard, _projectionCard, _wakeCard, _videoCard, _colorCard, _micCard, _speakerCard, _voiceCard, _keyboardBacklightCard, _alwaysOnUsbCard, _touchCard })
            card.Dispose();
    }

    private void Choices(FeatureCard card, StackPanel body, string id, string title,
        IEnumerable<HardwareChoice> options, string? confirmed, bool available, int columns,
        bool visible = true, string? domain = null, bool fitToContent = false)
    {
        if (!_choices.TryGetValue(id, out var choices))
        {
            choices = new(_window, title, Render, error => card.SetStatus(error.Message, announce: true), fitToContent: fitToContent);
            _choices.Add(id, choices);
        }
        choices.Update(options, confirmed, available, columns, visible, domain);
        card.Content(body, choices.View);
    }

    private void RenderKeyboardBacklight()
    {
        var snapshot = _keyboardBacklight.Snapshot;
        _keyboardBacklightCard.Update(snapshot.Supported && _keyboardBacklight.IsResponsive, body =>
        {
            var current = _keyboardBacklight.Snapshot;
            Choices(_keyboardBacklightCard, body, "keyboard", "键盘背光",
                SettingsOptionText.KeyboardBacklightStates(current.Levels).Select(state =>
                    new HardwareChoice(state.ToString(), SettingsOptionText.KeyboardBacklightLabel(current.Levels, state),
                        () => _keyboardBacklight.SetAsync(state))), current.State.ToString(),
                current.Supported && _keyboardBacklight.IsResponsive, Math.Max(1, current.Levels + 1));
            _keyboardBacklightCard.SetStatus("");
        });
    }

    private void RenderAlwaysOnUsb()
    {
        var current = _alwaysOnUsb.Snapshot;
        bool available = current.Available && _alwaysOnUsb.IsResponsive;
        _alwaysOnUsbCard.Update(current.Supported, body =>
        {
            Choices(_alwaysOnUsbCard, body, "usb", "Always-On USB",
                [new("off", "关闭", () => _alwaysOnUsb.SetAsync(AlwaysOnUsbMode.Off)),
                 new("sleep", "仅睡眠时开启", () => _alwaysOnUsb.SetAsync(AlwaysOnUsbMode.SleepOnly)),
                 new("always", "始终开启", () => _alwaysOnUsb.SetAsync(AlwaysOnUsbMode.Always))],
                current.Mode switch { AlwaysOnUsbMode.Off => "off", AlwaysOnUsbMode.SleepOnly => "sleep",
                    AlwaysOnUsbMode.Always => "always", _ => null }, available, 3);
            _alwaysOnUsbCard.SetStatus("");
        }, available);
    }

    internal void RenderTouch()
    {
        if (_closed) return;
        var controls = _touch.Where(control => control.State.Present || !control.IsResponsive).ToArray();
        _touchCard.Update(controls.Length != 0, body =>
        {
            if (controls.Length == 0) return;
            _touchCard.Options(body, controls.Select(control =>
            {
                var enabled = control.State.Enabled;
                return _touchCard.Option(control.Label, enabled == true,
                    () => SetTouchAsync(control, enabled != true),
                    enabled.HasValue && !control.Busy, keepInteractive: true);
            }).ToArray());
            foreach (var control in controls)
            {
                string detail = control.IsResponsive ? control.State.Detail : "设备响应超时。";
                if (detail.Length > 0) _touchCard.Note(body, $"{control.Label}：{detail}");
            }
        });
    }

    private async Task SetTouchAsync(TouchControl control, bool enabled)
    {
        _touchCard.SetStatus("");
        try { await control.SetAsync(enabled); }
        catch (Exception error)
        {
            if (!_closed) _touchCard.SetStatus($"{control.Label}：{error.Message}", announce: true);
        }
    }

    private void RenderAudio()
    {
        var audio = _audio.Snapshot;
        _micCard.Update(audio.Uplink, body =>
        {
            var current = _audio.Snapshot;
            var options = new List<HardwareChoice>();
            foreach (var (label, mode) in new[] { ("关闭降噪", "environmental"), ("单人通话", "private"), ("多人通话", "shared") })
            {
                if (mode == "shared" && !ElevocMicrophonePolicy.SupportsMultiplePeople(current.InternalMicrophone))
                    continue;
                options.Add(new(mode, label, () => _audio.SetMicrophoneAsync(mode)));
            }
            string? selected = ElevocMicrophonePolicy.SinglePerson(current.MicrophoneMode) ? "private"
                : ElevocMicrophonePolicy.MultiplePeople(current.MicrophoneMode) ? "shared"
                : current.MicrophoneMode == "environmental" ? "environmental" : null;
            Choices(_micCard, body, "microphone", "麦克风降噪", options, selected,
                current.Available && _audio.IsResponsive && !_audio.IsRegistering, options.Count,
                domain: current.CaptureIdentity);
            if (ElevocMicrophonePolicy.ShowVoice(current.InternalMicrophone, current.VoiceId, current.MicrophoneMode))
                _micCard.Options(body, _micCard.Option("仅听机主", current.MicrophoneMode == "voiceid",
                    () => _audio.SetMicrophoneAsync(current.MicrophoneMode == "voiceid" ? "private" : "voiceid"),
                    current.VoiceIdRegistered && !_audio.IsRegistering));
            if (ElevocMicrophonePolicy.ShowPosition(current.InternalMicrophone, current.Special, current.MicrophoneMode))
                _micCard.Options(body, _micCard.Option("人声定位", current.MicrophoneMode == "special",
                    () => _audio.SetMicrophoneAsync(current.MicrophoneMode == "special" ? "shared" : "special"), !_audio.IsRegistering));
            _micCard.Note(body, SettingsOptionText.MicrophoneDescription(current.MicrophoneMode));
            _micCard.SetStatus($"当前麦克风设备：{current.CaptureName}");
        }, audio.Available && _audio.IsResponsive);
        _speakerCard.Update(audio.Downlink, body =>
        {
            var current = _audio.Snapshot;
            _speakerCard.Options(body,
                _speakerCard.Option("仅保留人声", current.SpeakerMode == "enable",
                    () => _audio.SetSpeakerAsync(current.SpeakerMode != "enable"), !_audio.IsRegistering));
            _speakerCard.Note(body, current.SpeakerMode switch
            {
                "enable" => "电脑扬声器将仅播放人声，并过滤其他声音。",
                "disable" => "电脑扬声器将播放所有声音。",
                _ => ""
            });
            _speakerCard.SetStatus($"当前扬声器设备：{current.RenderName}");
        }, audio.Available && _audio.IsResponsive);
        bool voiceCompleted = _voiceWasRegistering && !_audio.IsRegistering;
        _voiceWasRegistering = _audio.IsRegistering;
        if (!_audio.IsRecording) _voiceRemainingSeconds = 0;
        _voiceCard.Update(audio.InternalMicrophone && audio.VoiceId, body =>
        {
            var current = _audio.Snapshot;
            _voiceCard.Note(body, current.VoiceIdRegistered ? "已注册声纹" : "尚未注册声纹，录制后可以启用仅听机主。");
            _voiceCard.Options(body,
                _voiceCard.Option(_audio.IsRegistering ? (_audio.IsRecording ? "停止录制" : "正在注册……")
                    : current.VoiceIdRegistered ? "重新录制（20 秒）" : "录制声纹（20 秒）", false, async () =>
                {
                    if (_audio.IsRecording) { _audio.StopRecording(); return; }
                    if (_audio.IsRegistering || _voiceStartPending) return;
                    _voiceStartPending = true;
                    try
                    {
                        if (!await ConfirmAsync("录制声纹", "将使用当前默认麦克风录制 20 秒。已有声纹会被新的注册结果替换；完成后启用仅听机主。", "开始录制")) return;
                        _voiceRemainingSeconds = 0;
                        var progress = new Progress<int>(seconds =>
                        {
                            if (_audio.IsRecording && seconds > 0)
                            {
                                _voiceRemainingSeconds = seconds;
                                _voiceCard.SetStatus(SettingsOptionText.VoiceRegistrationStatus(
                                    _audio.RegistrationStatus, true, seconds), VoiceReadingExample);
                            }
                        });
                        await _audio.RegisterVoiceAsync(progress);
                    }
                    finally { _voiceStartPending = false; }
                }, !_audio.IsRegistering || _audio.IsRecording, keepInteractive: true, isAction: true,
                    allowWhenUnavailable: _audio.IsRecording),
                _voiceCard.Option("读取声纹状态", false, _audio.InspectVoiceAsync,
                    current.VoiceIdRegistered && !_audio.IsRegistering, isAction: true),
                _voiceCard.Option("删除声纹", false, async () =>
                {
                    if (await ConfirmAsync("删除声纹", "确定删除当前声纹？将先关闭仅听机主，再删除声纹。删除后需要重新录制才能使用仅听机主。", "删除"))
                        await _audio.RemoveVoiceAsync();
                }, current.VoiceIdRegistered && !_audio.IsRegistering, isAction: true));
            _voiceCard.SetStatus(SettingsOptionText.VoiceRegistrationStatus(
                    _audio.RegistrationStatus, _audio.IsRecording, _voiceRemainingSeconds),
                _audio.IsRecording ? VoiceReadingExample : null,
                announce: voiceCompleted);
        }, audio.Available && _audio.IsResponsive);
    }

    private async Task<bool> ConfirmAsync(string title, string message, string primary)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = _host.XamlRoot,
            Title = title, Content = message,
            PrimaryButtonText = primary, CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void RenderColor()
    {
        var snapshot = _color.Snapshot;
        _colorCard.Update(snapshot.Visible, body =>
        {
            var current = _color.Snapshot;
            if (current.AdvancedColor is { } advanced)
            {
                var switches = new List<Button>();
                if (current.ShowHdr)
                    switches.Add(_colorCard.Option("HDR", advanced.HdrActive,
                        () => _color.SetAdvancedColorAsync(true, !advanced.HighDynamicRangeUserEnabled)));
                if (current.ShowAcm)
                    // HDR and WCG are mutually exclusive effective modes. The ACM
                    // switch reflects its independent user setting, including in HDR.
                    switches.Add(_colorCard.Option("ACM 自动颜色管理", advanced.WideColorUserEnabled,
                        () => _color.SetAdvancedColorAsync(false, !advanced.WideColorUserEnabled)));
                if (switches.Count > 0)
                    _colorCard.Options(body, switches.ToArray());
            }
            bool advancedColorActive = current.AdvancedColor?.HdrActive == true ||
                current.AdvancedColor?.AcmActive == true;
            Choices(_colorCard, body, "gamut", "色彩管理",
                current.Modes.Select(mode => new HardwareChoice(mode.Name,
                    SettingsOptionText.ColorLabel(mode.Name, mode.Brightness), () => _color.ApplyAsync(mode.Name))),
                current.CurrentMode, current.Available && _color.IsResponsive && !current.Blocked, 2,
                visible: !advancedColorActive && current.Modes.Count > 0,
                domain: current.DisplayIdentity + "|" + current.Backend, fitToContent: true);
            if (!advancedColorActive)
            {
                if (current.Backend == ColorGamutBackend.Icc)
                {
                    _colorCard.Options(body,
                        _colorCard.Option("切换色域时同时改变亮度", current.ApplyBrightness,
                            () => _color.SetBrightnessPreferenceAsync(!current.ApplyBrightness), current.Available),
                        _colorCard.Option("在线恢复校色文件", false, async () =>
                        {
                            if (await ConfirmAsync("在线恢复校色文件",
                                "在线恢复会将本机序列号发送至 Lenovo 校色服务，用于下载与验证本机内屏的工厂校色文件。是否继续？", "开始恢复"))
                                await _color.RecoverAsync();
                        }, current.Available, isAction: true));
                }
            }
            _colorCard.SetStatus(current.Backend == ColorGamutBackend.None && !advancedColorActive
                ? current.Message : SettingsOptionText.ColorStatus(current.CurrentMode, current.Message,
                    current.AdvancedColor?.HdrActive == true, current.AdvancedColor?.AcmActive == true));
        }, (snapshot.Available || snapshot.ShowHdr || snapshot.ShowAcm) && _color.IsResponsive);
    }

    private void RenderHpd()
    {
        var snapshot = _hpd.Snapshot;
        _wakeCard.Update(snapshot.Features.WakeSleepSection, body =>
        {
            var current = _hpd.Snapshot;
            if (current.State is not { } state) return;
            _wakeCard.Options(body,
                _wakeCard.Option("自动唤醒", state.ApproachEnabled,
                    () => _hpd.SetAsync(HpdSetting.AutoWake, state.ApproachEnabled ? 0 : 1)),
                _wakeCard.Option("自动睡眠", state.LeaveEnabled,
                    () => _hpd.SetAsync(HpdSetting.AutoSleep, state.LeaveEnabled ? 0 : 1)));
            _wakeCard.Note(body, "人离开后进入睡眠的速度", visible: state.LeaveEnabled);
            Choices(_wakeCard, body, "sleep-speed", "人离开后进入睡眠的速度",
                Enumerable.Range(0, 3).Select(value => new HardwareChoice(value.ToString(), new[] { "快", "中", "慢" }[value],
                    () => _hpd.SetAsync(HpdSetting.LeaveWaitTime, value))), state.LeaveWaitTimeRaw.ToString(),
                current.Available && _hpd.IsResponsive, 3, visible: state.LeaveEnabled);
            if (state.LeaveEnabled)
            {
                if (current.Features.CameraAssist)
                    _wakeCard.Options(body, _wakeCard.Option("人员辅助判定（面部识别数据）", state.CameraAssist,
                        () => _hpd.SetAsync(HpdSetting.CameraAssist, state.CameraAssist ? 0 : 1)));
            }
            _wakeCard.Note(body, string.Join("\n", new[]
            {
                state.ApproachEnabled ? "检测到人员靠近时自动唤醒电脑。" : "",
                state.LeaveEnabled ? "检测到人员离开后，按所选速度自动进入睡眠。" : ""
            }.Where(text => text.Length > 0)));
            _wakeCard.SetStatus("");
        }, snapshot.Available && _hpd.IsResponsive);
        _videoCard.Update(snapshot.Features.AutoVideoPause, body =>
        {
            if (_hpd.Snapshot.State is not { } state) return;
            _videoCard.Options(body, _videoCard.Option("人走暂停 / 人回播放", state.VideoPause,
                () => _hpd.SetAsync(HpdSetting.VideoPause, state.VideoPause ? 0 : 1)));
            _videoCard.Note(body, state.VideoPause
                ? "检测到人员离开时暂停播放，返回时恢复播放。"
                : "");
            _videoCard.SetStatus("");
        }, snapshot.Available && _hpd.IsResponsive);
    }
}
