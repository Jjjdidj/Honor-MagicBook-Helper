using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace HonorMagicBookHelper;

internal sealed record DriverTransferResult(
    bool Succeeded,
    int PackageCount,
    bool RebootRequired,
    string? Error,
    DateTime? WrittenAtUtc = null);

/// <summary>
/// Export and import of third-party Windows drivers through pnputil.
///
/// Export dumps the entire driver store into a temporary directory and
/// packs it into a single zip: this is a backup that survives
/// a system reinstall even if the HONOR catalogs stop
/// serving packages for the model by that time. Import unpacks such an archive and returns
/// the packages to the store, installing them on devices.
///
/// Both operations require administrator rights, so they run not in the
/// application itself but in a child process elevated through UAC. The child
/// process shows no windows of its own: it puts the result into a file that the parent reads.
/// </summary>
internal static class DriverTransferService
{
    internal const string ExportArgument = "--export-drivers";
    internal const string ImportArgument = "--import-drivers";

    private sealed record TransferLockInfo(int ProcessId, DateTime StartedAtUtc);

    // The result lives in a directory shared by all user accounts: the UAC prompt can
    // be confirmed by another administrator whose %LocalAppData% is not
    // accessible to the application. Elevated writes protect it with an admin/SYSTEM DACL.
    private static readonly string ResultDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "HonorMagicBookHelper");

    private static readonly string StagingRoot = Path.Combine(ResultDirectory, "Staging");
    private static readonly string LockFilePath = Path.Combine(ResultDirectory, "driver-transfer.lock");
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier UsersSid = new(WellKnownSidType.BuiltinUsersSid, null);

    private const int RebootRequiredExitCode = 3010;
    private static readonly Lock ActiveTransferLock = new();
    private static Process? _activeTransferProcess;

    private static string ResultPathFor(string runId) => Path.Combine(ResultDirectory, $"driver-transfer-{runId}.json");

    private static bool IsValidRunId(string? runId)
        => runId is { Length: 32 } && runId.All(Uri.IsHexDigit);

    internal static bool IsTrustedOwnerSid(SecurityIdentifier? ownerSid)
        => ownerSid is not null
            && (ownerSid.Equals(AdministratorsSid) || ownerSid.Equals(SystemSid));

    internal static bool IsTransferLockActive(
        int processId,
        DateTime startedAtUtc,
        Func<int, DateTime?> getProcessStartUtc)
    {
        if (processId <= 0)
            return false;

        var liveStart = getProcessStartUtc(processId);
        if (liveStart is null)
            return false;

        // Guard against PID reuse: a recycled PID starts well after the lock was written.
        return Math.Abs((liveStart.Value - startedAtUtc).TotalMinutes) < 2;
    }

    internal static bool ShouldAcceptResult(
        DriverTransferResult? result,
        int processExitCode,
        DateTime startedAtUtc)
    {
        if (result?.WrittenAtUtc is not { } writtenAt || writtenAt < startedAtUtc)
            return false;

        // Do not let a tampered/stale success payload override a failing child exit code.
        if (result.Succeeded && processExitCode != 0)
            return false;

        return true;
    }

    internal static bool HasActiveTransfer()
    {
        lock (ActiveTransferLock)
        {
            if (_activeTransferProcess is not null)
            {
                try
                {
                    if (!_activeTransferProcess.HasExited)
                        return true;
                }
                catch (Exception)
                {
                    // Treat an unreadable handle as no longer tracked.
                }

                _activeTransferProcess.Dispose();
                _activeTransferProcess = null;
            }
        }

        return IsCrossProcessTransferActive();
    }

    private static bool IsCrossProcessTransferActive()
    {
        try
        {
            if (!File.Exists(LockFilePath))
                return false;

            if ((File.GetAttributes(LockFilePath) & FileAttributes.ReparsePoint) != 0)
                return false;

            using var stream = new FileStream(LockFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var info = JsonSerializer.Deserialize<TransferLockInfo>(stream);
            if (info is null)
                return false;

            return IsTransferLockActive(info.ProcessId, info.StartedAtUtc, TryGetProcessStartUtc);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static DateTime? TryGetProcessStartUtc(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static FileStream? TryAcquireChildLock()
    {
        EnsureProtectedDirectory(ResultDirectory, allowUsersRead: true);
        FileStream? stream = null;
        try
        {
            if (File.Exists(LockFilePath)
                && (File.GetAttributes(LockFilePath) & FileAttributes.ReparsePoint) != 0)
            {
                AppLog.Error($"Refusing to open reparse-point driver transfer lock file: {LockFilePath}");
                return null;
            }

            stream = new FileStream(LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            ApplyProtectedFileAcl(LockFilePath, allowUsersRead: true);
            using var process = Process.GetCurrentProcess();
            var info = new TransferLockInfo(process.Id, process.StartTime.ToUniversalTime());
            stream.SetLength(0);
            JsonSerializer.Serialize(stream, info);
            stream.Flush(flushToDisk: true);
            return stream;
        }
        catch (IOException)
        {
            stream?.Dispose();
            return null;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    private static void ReleaseChildLock(FileStream? lockStream)
    {
        if (lockStream is null)
            return;

        try
        {
            lockStream.Dispose();
            TryDelete(LockFilePath);
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not release the driver transfer lock", exception);
        }
    }

    private static void ClearActiveTransfer(Process process)
    {
        lock (ActiveTransferLock)
        {
            if (ReferenceEquals(_activeTransferProcess, process))
            {
                _activeTransferProcess = null;
                process.Dispose();
            }
        }
    }

    internal static Task<DriverTransferResult> ExportAsync(
        string archivePath,
        CancellationToken cancellationToken = default)
        => RunElevatedAsync(ExportArgument, archivePath, cancellationToken);

    internal static Task<DriverTransferResult> ImportAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
        => RunElevatedAsync(ImportArgument, sourcePath, cancellationToken);

    private static async Task<DriverTransferResult> RunElevatedAsync(
        string argument,
        string path,
        CancellationToken cancellationToken)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException(L.T(
                "Не удалось определить путь к HonorMagicBookHelper.exe.",
                "Could not determine the path to HonorMagicBookHelper.exe.",
                "无法确定 HonorMagicBookHelper.exe 的路径。"));

        if (HasActiveTransfer())
            return new DriverTransferResult(false, 0, false, L.T(
                "Предыдущий перенос драйверов ещё выполняется. Дождитесь его завершения.",
                "A previous driver transfer is still running. Wait for it to finish.",
                "上一次驱动程序传输仍在运行，请等待其完成。"));

        var runId = Guid.NewGuid().ToString("N");
        var resultPath = ResultPathFor(runId);
        TryDelete(resultPath);
        var startedAtUtc = DateTime.UtcNow;
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        startInfo.ArgumentList.Add(argument);
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add(runId);

        AppLog.Info($"Starting elevated driver transfer: {argument} {path}");
        Process? process = null;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException(L.T(
                    "Не удалось запустить перенос драйверов.",
                    "Could not start the driver transfer.",
                    "无法启动驱动程序传输。"));
            lock (ActiveTransferLock)
                _activeTransferProcess = process;
            using var transferTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            transferTimeout.CancelAfter(TimeSpan.FromMinutes(11));
            try
            {
                await process.WaitForExitAsync(transferTimeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new DriverTransferResult(false, 0, false, L.T(
                    "Перенос драйверов превысил время ожидания и может ещё выполняться в фоне.",
                    "The driver transfer timed out and may still be running in the background.",
                    "驱动程序传输超时，可能仍在后台运行。"));
            }
            catch (OperationCanceledException)
            {
                // Do not kill pnputil mid-install; keep tracking it so a second transfer cannot overlap.
                throw;
            }
            var result = ReadResult(resultPath, startedAtUtc, process.ExitCode) ?? new DriverTransferResult(false, 0, false, L.T(
                $"Перенос драйверов завершился с кодом {process.ExitCode}.",
                $"The driver transfer exited with code {process.ExitCode}.",
                $"驱动程序传输失败，退出代码 {process.ExitCode}。"));
            ClearActiveTransfer(process);
            process = null;
            return result;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            if (process is not null)
                ClearActiveTransfer(process);
            // The user cancelled the UAC prompt — silently exit.
            throw new OperationCanceledException(cancellationToken);
        }
        catch
        {
            if (process is not null)
            {
                try
                {
                    if (process.HasExited)
                        ClearActiveTransfer(process);
                }
                catch (Exception)
                {
                    ClearActiveTransfer(process);
                }
            }
            throw;
        }
    }

    private static DriverTransferResult? ReadResult(string resultPath, DateTime startedAtUtc, int processExitCode)
    {
        try
        {
            if (!File.Exists(resultPath))
                return null;
            if ((File.GetAttributes(resultPath) & FileAttributes.ReparsePoint) != 0)
            {
                AppLog.Error("Refusing driver transfer result file because it is a reparse point");
                return null;
            }
            if (!HasTrustedFileSecurity(resultPath))
            {
                AppLog.Error("Refusing driver transfer result file with untrusted owner or writable ACL");
                return null;
            }
            using var stream = File.OpenRead(resultPath);
            var result = JsonSerializer.Deserialize<DriverTransferResult>(stream);
            if (!ShouldAcceptResult(result, processExitCode, startedAtUtc))
                return null;
            return result;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not read the driver transfer result", exception);
            return null;
        }
        finally
        {
            TryDelete(resultPath);
        }
    }

    private static bool HasTrustedFileSecurity(string path)
    {
        try
        {
            var security = new FileInfo(path).GetAccessControl();
            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsTrustedOwnerSid(owner))
                return false;

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                    continue;
                if (rule.IdentityReference is not SecurityIdentifier sid
                    || IsTrustedOwnerSid(sid))
                    continue;
                if ((rule.FileSystemRights & (FileSystemRights.Write
                        | FileSystemRights.WriteData
                        | FileSystemRights.AppendData
                        | FileSystemRights.Delete
                        | FileSystemRights.ChangePermissions
                        | FileSystemRights.TakeOwnership)) != 0)
                    return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not inspect driver transfer result file ACL", exception);
            return false;
        }
    }

    /// <summary>Child process: dumps the driver store into an archive.</summary>
    internal static int Export(string? archivePath, string? runId = null)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
            return 2;

        var resultPath = IsValidRunId(runId) ? ResultPathFor(runId!) : Path.Combine(ResultDirectory, "driver-transfer.json");
        FileStream? lockStream = null;
        string? staging = null;
        string? tempArchivePath = null;
        try
        {
            lockStream = TryAcquireChildLock();
            if (lockStream is null)
                return Fail(resultPath, L.T(
                    "Предыдущий перенос драйверов ещё выполняется. Дождитесь его завершения.",
                    "A previous driver transfer is still running. Wait for it to finish.",
                    "上一次驱动程序传输仍在运行，请等待其完成。"));

            staging = CreateStagingDirectory("DriverExport");
            var (exitCode, output) = RunPnpUtil("/export-driver", "*", staging);
            var packages = Directory.GetFiles(staging, "*.inf", SearchOption.AllDirectories).Length;
            if (exitCode != 0)
                return Fail(resultPath, L.T(
                    "Не удалось полностью выгрузить драйверы Windows.",
                    "Windows could not export all third-party drivers.",
                    "无法完整导出 Windows 第三方驱动。") + Detail(exitCode, output));

            if (packages == 0)
                return Fail(resultPath, L.T(
                    "Windows не вернула ни одного стороннего драйвера для выгрузки.",
                    "Windows returned no third-party drivers to export.",
                    "Windows 未返回可导出的第三方驱动程序。") + Detail(exitCode, output));

            var directory = Path.GetDirectoryName(Path.GetFullPath(archivePath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            // CSB-06: use an unpredictable sibling temp name instead of deleting a predictable
            // "<archivePath>.tmp" path that another process could have pre-created.
            var targetDir = string.IsNullOrEmpty(directory) ? "." : directory;
            tempArchivePath = Path.Combine(targetDir, $".{Path.GetFileName(archivePath)}.{Guid.NewGuid():N}.tmp");
            ZipFile.CreateFromDirectory(staging, tempArchivePath, CompressionLevel.Optimal, includeBaseDirectory: false);
            File.Move(tempArchivePath, archivePath, overwrite: true);
            tempArchivePath = null;
            AppLog.Info($"Exported {packages} driver package(s) to {archivePath}");
            return Succeed(resultPath, packages, rebootRequired: false);
        }
        catch (Exception exception)
        {
            AppLog.Error("Driver export failed", exception);
            return Fail(resultPath, exception.Message);
        }
        finally
        {
            if (tempArchivePath is not null)
                TryDelete(tempArchivePath);
            if (staging is not null)
                TryDeleteDirectory(staging);
            ReleaseChildLock(lockStream);
        }
    }

    /// <summary>Child process: restores drivers from an archive, a folder or a single inf.</summary>
    internal static int Import(string? sourcePath, string? runId = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return 2;

        var resultPath = IsValidRunId(runId) ? ResultPathFor(runId!) : Path.Combine(ResultDirectory, "driver-transfer.json");
        FileStream? lockStream = null;
        string? staging = null;
        try
        {
            lockStream = TryAcquireChildLock();
            if (lockStream is null)
                return Fail(resultPath, L.T(
                    "Предыдущий перенос драйверов ещё выполняется. Дождитесь его завершения.",
                    "A previous driver transfer is still running. Wait for it to finish.",
                    "上一次驱动程序传输仍在运行，请等待其完成。"));

            string[] arguments;
            int packages;
            if (File.Exists(sourcePath)
                && Path.GetExtension(sourcePath).Equals(".inf", StringComparison.OrdinalIgnoreCase))
            {
                arguments = ["/add-driver", Path.GetFullPath(sourcePath), "/install"];
                packages = 1;
            }
            else
            {
                var directory = sourcePath;
                if (File.Exists(sourcePath))
                {
                    staging = CreateStagingDirectory("DriverImport");
                    DriverArchive.Extract(sourcePath, staging);
                    directory = staging;
                }
                else if (!Directory.Exists(sourcePath))
                {
                    return Fail(resultPath, L.T(
                        "Файл или папка с драйверами не найдены.",
                        "The driver file or folder was not found.",
                        "未找到驱动文件或文件夹。"));
                }

                packages = Directory.GetFiles(directory, "*.inf", SearchOption.AllDirectories).Length;
                if (packages == 0)
                    return Fail(resultPath, L.T(
                        "В выбранном источнике нет файлов драйверов (*.inf).",
                        "The selected source contains no driver files (*.inf).",
                        "所选来源中没有驱动文件 (*.inf)。"));
                arguments = ["/add-driver", Path.Combine(Path.GetFullPath(directory), "*.inf"), "/subdirs", "/install"];
            }

            var (exitCode, output) = RunPnpUtil(arguments);
            var rebootRequired = exitCode == RebootRequiredExitCode;
            if (exitCode != 0 && !rebootRequired)
                return Fail(resultPath, L.T(
                    "Windows отклонила установку драйверов.",
                    "Windows rejected the driver installation.",
                    "Windows 拒绝了驱动程序安装。") + Detail(exitCode, output));

            AppLog.Info($"Imported {packages} driver package(s) from {sourcePath}");
            return Succeed(resultPath, packages, rebootRequired);
        }
        catch (Exception exception)
        {
            AppLog.Error("Driver import failed", exception);
            return Fail(resultPath, exception.Message);
        }
        finally
        {
            if (staging is not null)
                TryDeleteDirectory(staging);
            ReleaseChildLock(lockStream);
        }
    }

    private static (int ExitCode, string Output) RunPnpUtil(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        AppLog.Info($"Running pnputil {string.Join(' ', arguments)}");
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(L.T(
                "Не удалось запустить pnputil.",
                "Could not start pnputil.",
                "无法启动 pnputil。"));
        // Both streams are read before waiting for exit: a full driver store
        // produces output larger than the pipe buffer, and the process would block on writing.
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        // pnputil can hang on a corrupted package; without a limit the child
        // process with administrator rights would keep hanging after the window closes.
        if (!process.WaitForExit((int)TimeSpan.FromMinutes(10).TotalMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception)
            {
                AppLog.Error("Could not stop the hung pnputil process", exception);
            }
            AppLog.Error("pnputil did not finish in time");
            return (-1, "pnputil timed out");
        }
        AppLog.Info($"pnputil finished with code {process.ExitCode}");
        return (process.ExitCode, standardOutput.Result + standardError.Result);
    }

    // The tail of the pnputil output explains the failure better than the exit code, but it does not
    // fit into the message in full.
    private static string Detail(int exitCode, string output)
    {
        var detail = string.Join(' ', output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .TakeLast(3));
        return string.IsNullOrWhiteSpace(detail)
            ? $" (pnputil: {exitCode})"
            : $" (pnputil: {exitCode}) {detail}";
    }

    private static int Succeed(string resultPath, int packages, bool rebootRequired)
        => WriteResult(resultPath, new DriverTransferResult(true, packages, rebootRequired, null)) ? 0 : 1;

    private static int Fail(string resultPath, string error)
    {
        AppLog.Error($"Driver transfer failed: {error}");
        WriteResult(resultPath, new DriverTransferResult(false, 0, false, error));
        return 1;
    }

    private static bool WriteResult(string resultPath, DriverTransferResult result)
    {
        try
        {
            EnsureProtectedDirectory(ResultDirectory, allowUsersRead: true);
            if (File.Exists(resultPath)
                && (File.GetAttributes(resultPath) & FileAttributes.ReparsePoint) != 0)
            {
                AppLog.Error("Refusing to write driver transfer result through a reparse point");
                return false;
            }
            using var stream = File.Create(resultPath);
            JsonSerializer.Serialize(stream, result with { WrittenAtUtc = DateTime.UtcNow });
            stream.Flush(flushToDisk: true);
            ApplyProtectedFileAcl(resultPath, allowUsersRead: true);
            return true;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not write the driver transfer result", exception);
            return false;
        }
    }

    private static string CreateStagingDirectory(string name)
    {
        EnsureProtectedDirectory(ResultDirectory, allowUsersRead: true);
        EnsureProtectedDirectory(StagingRoot, allowUsersRead: false);
        var path = Path.Combine(StagingRoot, $"{name}-{Guid.NewGuid():N}");
        EnsureProtectedDirectory(path, allowUsersRead: false);
        DriverArchive.EnsureNoReparsePoints(ResultDirectory, path);
        return path;
    }

    private static void EnsureProtectedDirectory(string path, bool allowUsersRead)
    {
        var security = new DirectorySecurity();
        security.SetOwner(AdministratorsSid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            SystemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            AdministratorsSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        if (allowUsersRead)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                UsersSid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        if (Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Refusing to use reparse point directory: {path}");

            var info = new DirectoryInfo(path);
            var owner = info.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsTrustedOwnerSid(owner))
                throw new InvalidOperationException($"Refusing to reuse directory with untrusted owner ({owner?.Value}): {path}");

            info.SetAccessControl(security);
            return;
        }

        var created = new DirectoryInfo(path);
        created.Create(security);
    }

    private static void ApplyProtectedFileAcl(string path, bool allowUsersRead)
    {
        var security = new FileSecurity();
        security.SetOwner(AdministratorsSid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            SystemSid, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            AdministratorsSid, FileSystemRights.FullControl, AccessControlType.Allow));
        if (allowUsersRead)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                UsersSid, FileSystemRights.Read, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }

    /// <summary>
    /// Removes the shared ProgramData transfer result file and elevated temp staging
    /// directory during uninstall cleanup.
    /// </summary>
    internal static bool CleanupProgramData()
    {
        if (HasActiveTransfer())
        {
            AppLog.Info("Skipping ProgramData cleanup because a driver transfer is still active");
            return false;
        }

        var ok = true;
        try
        {
            if (Directory.Exists(ResultDirectory))
            {
                if (Directory.Exists(StagingRoot))
                    Directory.Delete(StagingRoot, recursive: true);
                foreach (var file in Directory.EnumerateFiles(ResultDirectory, "driver-transfer*.json"))
                    File.Delete(file);
                if (File.Exists(LockFilePath))
                    File.Delete(LockFilePath);
                if (!Directory.EnumerateFileSystemEntries(ResultDirectory).Any())
                    Directory.Delete(ResultDirectory, recursive: false);
            }
        }
        catch (Exception exception)
        {
            ok = false;
            AppLog.Error("Could not clean up driver transfer ProgramData state", exception);
        }

        if (!CleanupTempStaging())
            ok = false;
        return ok;
    }

    /// <summary>
    /// Removes any abandoned driver export/import staging directories under the current
    /// account's temp folder.
    /// </summary>
    internal static bool CleanupTempStaging()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "HonorMagicBookHelper");
        try
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
            return true;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not clean up driver transfer temp staging directory", exception);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (UnauthorizedAccessException) when (path.StartsWith(ResultDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            // The elevated child writes result files under ProgramData; an unelevated parent
            // may lack delete rights and each run uses its own GUID file name.
        }
        catch (Exception exception) { AppLog.Error($"Could not delete {path}", exception); }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception exception) { AppLog.Error($"Could not delete {path}", exception); }
    }
}
