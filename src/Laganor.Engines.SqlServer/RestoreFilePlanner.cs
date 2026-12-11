using System.Globalization;
using Laganor.Core.Backup;
using Laganor.Core.Staging;

namespace Laganor.Engines.SqlServer;

internal sealed record BackupFileEntry(string LogicalName, string Type);

internal sealed record FileRelocation(string LogicalName, string PhysicalPath);

internal static class RestoreFilePlanner
{
    public const string DataFileType = "D";
    public const string LogFileType = "L";
    public const string PrimaryDataExtension = ".mdf";
    public const string SecondaryDataExtension = ".ndf";
    public const string LogExtension = ".ldf";

    public static IReadOnlyList<FileRelocation> Plan(
        string newDatabaseName,
        IReadOnlyList<BackupFileEntry> files,
        string dataDirectory,
        string logDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newDatabaseName);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);

        var prefix = BackupFileName.SanitizeDatabaseName(newDatabaseName);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relocations = new List<FileRelocation>(files.Count);
        var primaryAssigned = false;

        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var isLog = string.Equals(file.Type, LogFileType, StringComparison.OrdinalIgnoreCase);
            var isData = string.Equals(file.Type, DataFileType, StringComparison.OrdinalIgnoreCase);

            var extension = isLog ? LogExtension
                : isData && !primaryAssigned ? PrimaryDataExtension
                : isData ? SecondaryDataExtension
                : "";
            primaryAssigned |= isData;

            var stem = $"{prefix}_{BackupFileName.SanitizeDatabaseName(file.LogicalName)}";
            var name = stem + extension;
            for (var suffix = 2; !used.Add(name); suffix++)
            {
                name = string.Create(CultureInfo.InvariantCulture, $"{stem}_{suffix}{extension}");
            }

            var directory = isLog ? logDirectory : dataDirectory;
            relocations.Add(new FileRelocation(file.LogicalName, StagingPathMap.CombineServerPath(directory, name)));
        }

        return relocations;
    }

    public static (string DataDirectory, string LogDirectory) ResolveDirectories(
        string? defaultDataPath,
        string? defaultLogPath,
        string? masterDataFile)
    {
        var masterDirectory = "";
        if (!string.IsNullOrWhiteSpace(masterDataFile))
        {
            var cut = masterDataFile.LastIndexOfAny(['\\', '/']);
            masterDirectory = cut >= 0 ? masterDataFile[..(cut + 1)] : "";
        }

        var data = string.IsNullOrWhiteSpace(defaultDataPath) ? masterDirectory : defaultDataPath;
        var log = string.IsNullOrWhiteSpace(defaultLogPath) ? data : defaultLogPath;
        return (data, log);
    }
}
