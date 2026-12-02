using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Drtui;

internal sealed record HostsEntry(string IpAddress, string Hostname);

internal sealed record HostsUpdateResult(
    bool Applied,
    string Path,
    string IpAddress,
    IReadOnlyList<string> Hostnames,
    string? Error = null);

internal sealed record HostsRevertResult(
    bool Reverted,
    bool HadEntries,
    string Path,
    string? Error = null);

internal static class HostsFileManager
{
    private static readonly Regex PlanIdPattern = new("^[a-z][a-z0-9_-]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly Regex HostnamePattern = new(
        "^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*$",
        RegexOptions.CultureInvariant);

    internal static string DefaultPath() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts")
        : "/etc/hosts";

    internal static string StartMarker(string planId) => $"# >>> drtui wet-run: {planId}";
    internal static string EndMarker(string planId) => $"# <<< drtui wet-run: {planId}";

    internal static string? ValidatePlanId(string? planId) =>
        !string.IsNullOrWhiteSpace(planId) && PlanIdPattern.IsMatch(planId)
            ? null
            : "Plan ID must match ^[a-z][a-z0-9_-]{0,62}$.";

    internal static string? ValidateIpAddress(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return "IP address is required.";
        var trimmed = ipAddress.Trim();
        if (trimmed.Any(char.IsWhiteSpace)) return "IP address must not contain whitespace.";
        return IPAddress.TryParse(trimmed, out _) ? null : $"Invalid IP address '{trimmed}'.";
    }

    internal static string? ValidateHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return "Hostname is required.";
        var trimmed = hostname.Trim();
        if (trimmed.Length > 253 || !HostnamePattern.IsMatch(trimmed))
            return $"Invalid hostname '{trimmed}'.";
        return null;
    }

    internal static bool IsWildcardDomain(string? domain) =>
        !string.IsNullOrWhiteSpace(domain) && domain.Trim().StartsWith("*.", StringComparison.Ordinal);

    internal static string? ValidateDomainEntry(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return "Domain is required.";
        var trimmed = domain.Trim();
        if (trimmed.StartsWith("*.", StringComparison.Ordinal))
        {
            var baseDomain = trimmed[2..];
            if (trimmed.Length > 253 || !baseDomain.Contains('.') || ValidateHostname(baseDomain) is not null)
                return $"Invalid wildcard domain '{trimmed}'.";
            return null;
        }
        return ValidateHostname(trimmed);
    }

    internal static bool MatchesWildcard(string hostname, string wildcardDomain)
    {
        if (!IsWildcardDomain(wildcardDomain) || string.IsNullOrWhiteSpace(hostname)) return false;
        var suffix = wildcardDomain.Trim()[1..]; // ".example.com"
        var normalized = hostname.Trim().TrimEnd('.');
        return normalized.Length > suffix.Length &&
               normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    internal static HostsUpdateResult Apply(
        string planId,
        string ipAddress,
        IReadOnlyList<string> hostnames,
        string? hostsFilePath = null)
    {
        if (ValidatePlanId(planId) is { } planError)
            throw new InvalidDataException(planError);
        if (ValidateIpAddress(ipAddress) is { } ipError)
            throw new InvalidDataException(ipError);
        if (hostnames is null || hostnames.Count == 0)
            throw new InvalidDataException("At least one hostname is required to update the hosts file.");

        var normalizedIp = IPAddress.Parse(ipAddress.Trim()).ToString();
        var normalizedHosts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in hostnames)
        {
            if (ValidateHostname(raw) is { } hostError)
                throw new InvalidDataException(hostError);
            var clean = raw.Trim().ToLowerInvariant();
            if (seen.Add(clean)) normalizedHosts.Add(clean);
        }

        var path = hostsFilePath ?? DefaultPath();
        try
        {
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            var newline = DetectNewline(existing);
            var (stripped, _) = StripManagedBlock(existing, planId);

            var blockLines = new List<string> { StartMarker(planId) };
            foreach (var host in normalizedHosts)
                blockLines.Add($"{normalizedIp} {host}");
            blockLines.Add(EndMarker(planId));

            var builder = new StringBuilder();
            if (stripped.Length > 0)
            {
                builder.Append(stripped);
                if (!stripped.EndsWith('\n')) builder.Append(newline);
            }
            builder.Append(string.Join(newline, blockLines));
            builder.Append(newline);

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));

            return new HostsUpdateResult(true, path, normalizedIp, normalizedHosts);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            var hint = OperatingSystem.IsWindows()
                ? "Run this terminal as Administrator or add the entries manually."
                : "Run with sudo/root privileges or add the entries manually.";
            return new HostsUpdateResult(
                false,
                path,
                normalizedIp,
                normalizedHosts,
                $"Could not write hosts file '{path}': {error.Message} {hint}");
        }
    }

    internal static HostsRevertResult Revert(string planId, string? hostsFilePath = null)
    {
        if (ValidatePlanId(planId) is { } planError)
            throw new InvalidDataException(planError);

        var path = hostsFilePath ?? DefaultPath();
        if (!File.Exists(path))
            return new HostsRevertResult(true, false, path);

        try
        {
            var existing = File.ReadAllText(path);
            var (stripped, hadBlock) = StripManagedBlock(existing, planId);
            if (!hadBlock)
                return new HostsRevertResult(true, false, path);

            File.WriteAllText(path, stripped, new UTF8Encoding(false));
            return new HostsRevertResult(true, true, path);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            var hint = OperatingSystem.IsWindows()
                ? "Run this terminal as Administrator or remove the drtui block manually."
                : "Run with sudo/root privileges or remove the drtui block manually.";
            return new HostsRevertResult(
                false,
                true,
                path,
                $"Could not update hosts file '{path}': {error.Message} {hint}");
        }
    }

    internal static IReadOnlyList<HostsEntry> ReadManagedEntries(string planId, string? hostsFilePath = null)
    {
        if (ValidatePlanId(planId) is { } planError)
            throw new InvalidDataException(planError);

        var path = hostsFilePath ?? DefaultPath();
        if (!File.Exists(path)) return [];

        var start = StartMarker(planId);
        var end = EndMarker(planId);
        var entries = new List<HostsEntry>();
        var inBlock = false;
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var trimmed = rawLine.Trim();
            if (trimmed == start) { inBlock = true; continue; }
            if (trimmed == end) { inBlock = false; continue; }
            if (!inBlock || trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                for (var i = 1; i < parts.Length; i++)
                    entries.Add(new HostsEntry(parts[0], parts[i]));
            }
        }
        return entries;
    }

    private static string DetectNewline(string content) =>
        content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" :
        content.Contains('\n') ? "\n" : Environment.NewLine;

    private static (string Content, bool Found) StripManagedBlock(string content, string planId)
    {
        if (string.IsNullOrEmpty(content)) return ("", false);

        var start = StartMarker(planId);
        var end = EndMarker(planId);
        var newline = DetectNewline(content);
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var hadTrailingNewline = content.EndsWith('\n');
        var effectiveLength = hadTrailingNewline ? lines.Length - 1 : lines.Length;

        var kept = new List<string>(effectiveLength);
        var inBlock = false;
        var found = false;

        for (var i = 0; i < effectiveLength; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed == start)
            {
                inBlock = true;
                found = true;
                continue;
            }
            if (inBlock)
            {
                if (trimmed == end) inBlock = false;
                continue;
            }
            kept.Add(lines[i]);
        }

        if (!found) return (content, false);
        if (kept.Count == 0) return ("", true);
        return (string.Join(newline, kept) + (hadTrailingNewline ? newline : ""), true);
    }
}
