using System.IO.Compression;

namespace HonorMagicBookHelper;

/// <summary>
/// Unpacks a driver archive into a directory this application created.
///
/// Two things can go wrong with an archive somebody else made: a path that climbs out of
/// the destination (checked before creating files), and a package that expands past
/// MaxTotalBytes (enforced while streaming bytes out; callers clean up partial output on
/// failure). The bounds are generous - the largest HONOR driver package is a few hundred
/// megabytes - and exist so that a bad archive becomes an error instead of a full disk.
///
/// One implementation for both callers. The transfer path and the update path used to carry
/// their own copies, and only one of them had the bounds.
/// </summary>
internal static class DriverArchive
{
    internal const int DefaultMaxEntries = 20_000;
    internal const long DefaultMaxTotalBytes = 8L * 1024 * 1024 * 1024;
    internal const long DefaultMaxEntryBytes = 2L * 1024 * 1024 * 1024;
    internal const int DefaultMaxArchives = 128;

    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlinkType = 0xA000;

    /// <summary>
    /// Shared budget across an outer archive and any nested archives unpacked from it,
    /// so multiple inner zips cannot each reset the total byte or entry allowance.
    /// </summary>
    internal sealed class ExtractionBudget
    {
        private readonly long _maxTotalBytes;
        private readonly int _maxEntries;
        private readonly int _maxArchives;
        private long _totalBytes;
        private int _entries;
        private int _archives;

        internal ExtractionBudget(
            long maxTotalBytes = DefaultMaxTotalBytes,
            int maxEntries = DefaultMaxEntries,
            int maxArchives = DefaultMaxArchives)
        {
            _maxTotalBytes = maxTotalBytes;
            _maxEntries = maxEntries;
            _maxArchives = maxArchives;
        }

        internal long TotalBytes => _totalBytes;
        internal int Entries => _entries;
        internal int Archives => _archives;

        internal void ConsumeArchive()
        {
            _archives++;
            if (_archives > _maxArchives)
                throw new InvalidDataException(L.T(
                    "Архив драйверов содержит слишком много вложенных архивов.",
                    "The driver archive contains too many nested archives.",
                    "驱动压缩包里的嵌套压缩包过多。"));
        }

        internal void ConsumeEntry()
        {
            _entries++;
            if (_entries > _maxEntries)
                throw new InvalidDataException(L.T(
                    "Архив драйверов содержит слишком много файлов.",
                    "The driver archive contains too many files.",
                    "驱动压缩包里的文件太多。"));
        }

        internal void ConsumeBytes(long bytes)
        {
            _totalBytes += bytes;
            if (_totalBytes > _maxTotalBytes)
                throw new InvalidDataException(L.T(
                    "Архив драйверов слишком велик для распаковки.",
                    "The driver archive is too large to extract.",
                    "驱动压缩包解压后体积过大。"));
        }
    }

    internal static bool IsUnsafeEntryAttributes(int externalAttributes)
    {
        var unixMode = (externalAttributes >> 16) & UnixFileTypeMask;
        if (unixMode == UnixSymlinkType)
            return true;
        return (externalAttributes & (int)FileAttributes.ReparsePoint) != 0;
    }

    internal static void EnsureNoReparsePoints(string rootDirectory, string targetPath)
    {
        var fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var fullTarget = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar);

        if (Directory.Exists(fullRoot)
            && (File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(L.T(
                "Целевая папка распаковки является ссылкой и не может использоваться.",
                "The extraction folder is a reparse point and cannot be used.",
                "解压目标目录是链接或重解析点，无法使用。"));

        if (string.Equals(fullRoot, fullTarget, StringComparison.OrdinalIgnoreCase))
            return;

        var relative = Path.GetRelativePath(fullRoot, fullTarget);
        if (relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException(L.T(
                "Архив драйверов содержит небезопасный путь.",
                "The driver archive contains an unsafe path.",
                "驱动压缩包包含不安全的路径。"));

        var current = fullRoot;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(L.T(
                    "Архив драйверов содержит небезопасный путь.",
                    "The driver archive contains an unsafe path.",
                    "驱动压缩包包含不安全的路径。"));
        }
    }

    internal static void Extract(string archivePath, string destinationDirectory)
        => Extract(archivePath, destinationDirectory, new ExtractionBudget(), CancellationToken.None);

    internal static void Extract(
        string archivePath,
        string destinationDirectory,
        ExtractionBudget budget,
        CancellationToken cancellationToken = default)
    {
        budget.ConsumeArchive();
        var fullRoot = Path.GetFullPath(destinationDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var destinationRoot = fullRoot + Path.DirectorySeparatorChar;
        EnsureNoReparsePoints(fullRoot, fullRoot);

        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > DefaultMaxEntries)
            throw new InvalidDataException(L.T(
                "Архив драйверов содержит слишком много файлов.",
                "The driver archive contains too many files.",
                "驱动压缩包里的文件太多。"));

        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ConsumeEntry();

            // A symlink entry cannot be trusted in an elevated extraction directory.
            if (IsUnsafeEntryAttributes(entry.ExternalAttributes))
                throw new InvalidDataException(L.T(
                    "Архив драйверов содержит небезопасную ссылку.",
                    "The driver archive contains an unsafe symbolic link.",
                    "驱动压缩包包含不安全的符号链接。"));

            // A negative length is an entry that announces no size: it cannot be bounded, so
            // it is refused rather than unpacked blind.
            if (entry.Length < 0 || entry.Length > DefaultMaxEntryBytes)
                throw new InvalidDataException(L.T(
                    "Архив драйверов содержит слишком большой файл.",
                    "The driver archive contains an oversized file.",
                    "驱动压缩包里有超大文件。"));

            // GetFullPath resolves ".." and drops a rooted name, so the comparison below sees
            // where the entry would really land. The trailing separator keeps a sibling
            // directory whose name merely starts the same way from passing.
            var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName));
            if (!destinationPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.T(
                    "Архив драйверов содержит небезопасный путь.",
                    "The driver archive contains an unsafe path.",
                    "驱动压缩包包含不安全的路径。"));

            EnsureNoReparsePoints(fullRoot, destinationPath);

            // A directory entry carries a trailing separator and no name of its own.
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                EnsureNoReparsePoints(fullRoot, destinationPath);
                continue;
            }

            var parentDirectory = Path.GetDirectoryName(destinationPath)!;
            Directory.CreateDirectory(parentDirectory);
            EnsureNoReparsePoints(fullRoot, parentDirectory);

            // CreateNew refuses to overwrite an existing file or follow a planted target.
            long entryBytes = 0;
            using var source = entry.Open();
            using var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entryBytes += read;
                if (entryBytes > DefaultMaxEntryBytes)
                    throw new InvalidDataException(L.T(
                        "Архив драйверов содержит слишком большой файл.",
                        "The driver archive contains an oversized file.",
                        "驱动压缩包里有超大文件。"));
                budget.ConsumeBytes(read);
                destination.Write(buffer, 0, read);
            }
        }
    }
}
