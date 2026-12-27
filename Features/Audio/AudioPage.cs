namespace HonorMagicBookHelper;

/// <summary>
/// The two halves of PC Manager's smart audio page that can be reproduced here: the speaker
/// presets and the microphone pickup modes. Both are settings the driver already understands -
/// the window writes them, reads them back, and shows what the driver reports rather than
/// claiming an effect it cannot measure.
///
/// Each card is built only when its store exists, so a machine with one of them still gets a
/// usable page and a machine with neither never sees the page at all.
/// </summary>
internal sealed class AudioPage : ControlPanelPage
{
    private readonly List<(AudioProfile Profile, RadioButton Button)> _profiles = [];
    private readonly List<(MicrophoneScene Scene, RadioButton Button)> _scenes = [];
    private Label? _speakerStatus;
    private Label? _microphoneStatus;
    private bool _updating;
    private bool _busy;
    private bool _microphoneBusy;
    private int _speakerRefreshGeneration;
    private int _microphoneRefreshGeneration;
    private int _speakerGeneration;
    private int _microphoneGeneration;
    private AudioProfile? _pendingDtsProfile;
    private int _pendingDtsGeneration;

    internal bool HasSpeakerCard => _profiles.Count > 0;

    internal bool HasMicrophoneCard => _scenes.Count > 0;

    internal AudioPage(ControlPanelForm owner) : base(owner)
    {
        BuildHeader(
            L.T("Звук", "Audio", "音频"));

        if (SpeakerEffectController.IsAvailable)
            BuildSpeakerCard();

        if (MicrophoneSceneController.IsAvailableCached)
            BuildMicrophoneCard();

        AudioController.DtsWriteCompleted += OnDtsWriteCompleted;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            AudioController.DtsWriteCompleted -= OnDtsWriteCompleted;
        base.Dispose(disposing);
    }

    private void OnDtsWriteCompleted(AudioProfile profile, SpeakerWriteStatus status)
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || _pendingDtsProfile != profile || _pendingDtsGeneration != _speakerGeneration)
                    return;

                _pendingDtsProfile = null;
                if (_speakerStatus is { } statusLabel)
                {
                    if (status == SpeakerWriteStatus.Applied)
                        SetApplied(statusLabel);
                    else
                        SetStatus(statusLabel, DescribeOutcome(HardwareApplyOutcome.Failed, L.T(
                            "Служба DTS:X Ultra не приняла профиль звука.",
                            "DTS:X Ultra did not accept the audio profile.",
                            "DTS:X Ultra 没有接受该音效模式。")), AppTheme.Danger);
                }

                _ = RefreshSpeakerAsync();
            });
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void BuildSpeakerCard()
    {
        var isNahimic = SpeakerEffectController.ActiveBackend == SpeakerBackendKind.Nahimic;
        var card = CreateSection(
            L.T("Воспроизведение", "Speaker playback", "扬声器播放效果"),
            isNahimic
                ? L.T("«Динамический» подстраивается под звук. Некоторым плеерам нужен перезапуск воспроизведения.",
                    "Dynamic adapts to audio. Some players need playback restarted to take effect.",
                    "「动态」随内容自动调整，部分播放器需重新开始播放生效。")
                : L.T("Некоторым плеерам нужен перезапуск воспроизведения.",
                    "Some players need playback restarted to take effect.",
                    "部分播放器需重新开始播放生效。"),
            PanelIcon.Speaker);

        var choices = new List<RadioButton>();
        foreach (var profile in SpeakerEffectController.Profiles)
        {
            var value = profile;
            // No per-option icon: the profile is a name, and the icons this page used to
            // borrow (display, bolt, gear) described a different page's subject.
            var button = CreateChoice(SpeakerEffectController.Name(value));
            button.CheckedChanged += (_, _) =>
            {
                if (!_updating && button.Checked)
                    _ = ApplyProfileAsync(value);
            };

            _profiles.Add((value, button));
            choices.Add(button);
        }

        card.Controls.Add(CreateChoiceGrid(choices));

        _speakerStatus = CreateStatusLabel();
        card.Controls.Add(_speakerStatus);
    }

    private void BuildMicrophoneCard()
    {
        var card = CreateSection(
            L.T("Микрофон", "Microphone", "麦克风拾音"),
            null,
            PanelIcon.Microphone);

        var buttons = new List<RadioButton>();
        foreach (var scene in new[] { MicrophoneScene.Single, MicrophoneScene.Group, MicrophoneScene.Ambient })
        {
            var value = scene;
            var button = CreateChoice(MicrophoneSceneController.Name(value));
            button.CheckedChanged += (_, _) =>
            {
                if (!_updating && button.Checked)
                    _ = ApplyMicrophoneAsync(value);
            };

            _scenes.Add((scene, button));
            buttons.Add(button);
        }

        card.Controls.Add(CreateChoiceGroup(buttons));

        _microphoneStatus = CreateStatusLabel();
        card.Controls.Add(_microphoneStatus);
    }

    internal override void RefreshState()
    {
        if (IsDisposed)
            return;

        // DI-A1: read speaker and microphone backends independently so a hung microphone RPC
        // cannot stall updates to the speaker card.
        if (_profiles.Count > 0)
            _ = RefreshSpeakerAsync();
        if (_scenes.Count > 0)
            _ = RefreshMicrophoneAsync();
    }

    private async Task RefreshSpeakerAsync()
    {
        var generation = ++_speakerRefreshGeneration;
        AudioProfile? profile;
        try
        {
            profile = await Task.Run(() => AudioController.Current);
        }
        catch (Exception exception)
        {
            AppLog.Error("Background speaker audio state read failed", exception);
            return;
        }

        if (IsDisposed || generation != _speakerRefreshGeneration || _busy)
            return;

        _updating = true;
        try
        {
            foreach (var (value, button) in _profiles)
                button.Checked = profile == value;
        }
        finally
        {
            _updating = false;
        }
    }

    private async Task RefreshMicrophoneAsync()
    {
        var generation = ++_microphoneRefreshGeneration;
        MicrophoneScene? scene;
        try
        {
            scene = await Task.Run(() => AudioController.Microphone);
        }
        catch (Exception exception)
        {
            AppLog.Error("Background microphone audio state read failed", exception);
            return;
        }

        if (IsDisposed || generation != _microphoneRefreshGeneration || _microphoneBusy)
            return;

        _updating = true;
        try
        {
            foreach (var (value, button) in _scenes)
                button.Checked = scene == value;
        }
        finally
        {
            _updating = false;
        }
    }

    private async Task ApplyMicrophoneAsync(MicrophoneScene scene)
    {
        if (_microphoneBusy)
        {
            RefreshState();
            return;
        }

        _microphoneBusy = true;
        var generation = ++_microphoneGeneration;
        if (_microphoneStatus is not null)
            SetBusy(_microphoneStatus, L.T("Применяется…", "Applying…", "正在应用…"));
        foreach (var (_, button) in _scenes)
            button.Enabled = false;

        HardwareApplyOutcome outcome = HardwareApplyOutcome.Failed;
        string? error = null;
        try
        {
            (outcome, error) = await AudioController.ApplyMicrophoneAsync(scene);
        }
        catch (Exception exception)
        {
            AppLog.Error($"Unexpected microphone scene error for {scene}", exception);
            error = L.T(
                "Драйвер не принял режим микрофона.",
                "The driver did not accept the microphone mode.",
                "驱动没有接受麦克风拾音模式。");
        }
        finally
        {
            _microphoneBusy = false;
        }

        if (IsDisposed || generation != _microphoneGeneration)
            return;

        foreach (var (_, button) in _scenes)
            button.Enabled = true;

        if (_microphoneStatus is not null)
        {
            if (outcome == HardwareApplyOutcome.Applied)
                SetApplied(_microphoneStatus);
            else
                SetStatus(_microphoneStatus, DescribeOutcome(outcome, error),
                    outcome == HardwareApplyOutcome.Declined ? null : AppTheme.Danger);
        }

        RefreshState();
    }

    private async Task ApplyProfileAsync(AudioProfile profile)
    {
        if (_busy)
        {
            RefreshState();
            return;
        }

        _busy = true;
        var generation = ++_speakerGeneration;
        _pendingDtsProfile = null;
        var status = _speakerStatus;
        if (status is not null)
            SetBusy(status, L.T("Применяется…", "Applying…", "正在应用…"));
        foreach (var (_, button) in _profiles)
            button.Enabled = false;

        HardwareApplyOutcome outcome = HardwareApplyOutcome.Failed;
        string? error = null;
        try
        {
            (outcome, error) = await AudioController.ApplyAsync(profile);
        }
        catch (Exception exception)
        {
            AppLog.Error($"Unexpected audio profile error for {profile}", exception);
            error = L.T(
                "Не удалось применить звуковой профиль.",
                "Could not apply the audio profile.",
                "无法应用音效模式。");
        }
        finally
        {
            _busy = false;
        }

        if (IsDisposed || generation != _speakerGeneration)
            return;

        foreach (var (_, button) in _profiles)
            button.Enabled = true;

        if (status is not null)
        {
            if (outcome == HardwareApplyOutcome.Applied)
            {
                SetApplied(status);
            }
            else
            {
                if (outcome == HardwareApplyOutcome.Busy
                    && SpeakerEffectController.ActiveBackend == SpeakerBackendKind.DtsXUltra)
                {
                    // CC2-02: reconcile when the in-flight native DTS write finishes.
                    _pendingDtsProfile = profile;
                    _pendingDtsGeneration = generation;
                }

                SetStatus(status, DescribeOutcome(outcome, error),
                    outcome == HardwareApplyOutcome.Declined ? null : AppTheme.Danger);
            }
        }

        RefreshState();
    }
}
