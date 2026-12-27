namespace HonorMagicBookHelper;

internal static class BatteryProtectionMenu
{
    internal static void Build(NativePopupMenu menu)
    {
        // Until the mode is known, no item should look selected. Read the same normalized
        // state as the page so a transient (0,0) pair is not replaced by a stored mode.
        var currentMode = DeviceState.Read().BatteryMode;

        menu.AddItem(
            L.T("Отключено", "Disabled", "关闭"),
            async () => await ApplyModeAsync(BatteryProtectionMode.Disabled),
            @checked: currentMode == BatteryProtectionMode.Disabled);
        menu.AddSeparator();
        menu.AddItem(
            L.T("Дом (до 70%)", "Home (up to 70%)", "居家（上限 70%）"),
            async () => await ApplyModeAsync(BatteryProtectionMode.Home),
            @checked: currentMode == BatteryProtectionMode.Home);
        menu.AddItem(
            L.T("Офис (до 90%)", "Office (up to 90%)", "办公（上限 90%）"),
            async () => await ApplyModeAsync(BatteryProtectionMode.Office),
            @checked: currentMode == BatteryProtectionMode.Office);
        menu.AddItem(
            L.T("Путешествия (до 100%)", "Travel (up to 100%)", "出行（上限 100%）"),
            async () => await ApplyModeAsync(BatteryProtectionMode.Travel),
            @checked: currentMode == BatteryProtectionMode.Travel);

        var oneTimeRestore = HardwareSettings.OneTimeFullChargeRestoreMode;
        var canStartOneTime = oneTimeRestore is null
            && currentMode is not null and not BatteryProtectionMode.Disabled;
        menu.AddSeparator();
        menu.AddItem(
            L.T("Зарядить до 100% один раз", "Charge to 100% once", "临时充满一次"),
            async () =>
            {
                if (oneTimeRestore is { } restore)
                    await ApplyModeAsync(restore);
                else if (currentMode is { } previous && previous != BatteryProtectionMode.Disabled)
                    await ApplyOneTimeFullChargeAsync(previous);
            },
            enabled: oneTimeRestore.HasValue || canStartOneTime,
            @checked: oneTimeRestore.HasValue,
            tooltip: L.T(
                "Временно снимает ограничение до следующего отключения зарядки или перезагрузки.",
                "Temporarily lifts the limit until the next unplug or reboot.",
                "临时充满至 100%，下次拔电或重启后自动恢复原上限。"));
    }

    private static Task ApplyModeAsync(BatteryProtectionMode mode)
        => HardwareCommand.ApplyAsync(
            () => PrivilegedHardware.TryRunBatteryTaskAsync(mode),
            "--set-battery-mode",
            mode.ToString(),
            L.T("Не удалось запустить настройку батареи.",
                "Could not start battery configuration.",
                "无法应用电池充电设置。"),
            () =>
            {
                BatteryProtectionService.ClearOneTimeFullCharge();
                HardwareSettings.BatteryProtection = mode;
                // The user's choice is needed after wake-up too: polling the sensors
                // would overwrite BatteryProtection with whatever is left in the EC.
                HardwareSettings.PreferredBatteryProtection = mode;
            });

    private static Task ApplyOneTimeFullChargeAsync(BatteryProtectionMode restoreMode)
        => HardwareCommand.ApplyAsync(
            () => PrivilegedHardware.TryRunBatteryTaskAsync(BatteryProtectionMode.Disabled),
            "--set-battery-mode",
            BatteryProtectionMode.Disabled.ToString(),
            L.T("Не удалось запустить настройку батареи.",
                "Could not start battery configuration.",
                "无法应用电池充电设置。"),
            () => BatteryProtectionService.StartOneTimeFullCharge(restoreMode));
}
