using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Drtui;

internal sealed record WetRunRecord(
    string PlanId,
    string PlanName,
    string Provider,
    string Cli,
    string InstanceId,
    string InstanceName,
    string InstanceIp,
    string Region,
    string Size,
    string Image,
    string HostsFilePath,
    IReadOnlyList<string> Hostnames,
    bool HostsApplied,
    string? WorkDirectory,
    IReadOnlyList<string> ExecutedSteps,
    DateTimeOffset StartedAtUtc);

internal static class WetRunState
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal static string StatePath(string planId, string? root = null)
    {
        if (HostsFileManager.ValidatePlanId(planId) is { } error)
            throw new InvalidDataException(error);

        var baseDir = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "drtui", "wet-runs");
        return Path.Combine(baseDir, $"{planId}.json");
    }

    internal static string Save(WetRunRecord record, string? root = null)
    {
        var path = StatePath(record.PlanId, root);
        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to save wet-run state through a linked directory.");

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            var user = WindowsIdentity.GetCurrent().User
                ?? throw new IOException("Cannot determine the current Windows user for wet-run state permissions.");
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to overwrite a linked wet-run state file.");

        var json = JsonSerializer.Serialize(record, JsonOptions);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(json);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return path;
    }

    internal static WetRunRecord? Load(string planId, string? root = null)
    {
        var path = StatePath(planId, root);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<WetRunRecord>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void Delete(string planId, string? root = null)
    {
        var path = StatePath(planId, root);
        if (File.Exists(path)) File.Delete(path);
    }
}
