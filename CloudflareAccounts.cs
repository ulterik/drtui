using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Drtui;

internal sealed record CloudflareAccount(string Id, string Name);
internal sealed record CloudflareZone(string Id, string Name);
internal sealed record CloudflareIdentity(bool Authenticated, IReadOnlyList<CloudflareAccount> Accounts);

internal sealed class CloudflareAccounts(
    Func<IReadOnlyList<string>, CancellationToken, Task<SetupCommandResult>>? run = null)
{
    internal async Task<CloudflareIdentity> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var result = await (run ?? RunAsync)(["auth", "whoami"], cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidDataException("cf account discovery failed. Check your CLI version, authentication, and network access.");
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("authenticated", out var authenticated) ||
                authenticated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("cf returned an invalid authentication response.");
            if (!authenticated.GetBoolean()) return new CloudflareIdentity(false, []);
            if (!root.TryGetProperty("tokenValid", out var valid) ||
                valid.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("cf did not report whether its credentials are valid.");
            if (!valid.GetBoolean()) return new CloudflareIdentity(false, []);
            if (!root.TryGetProperty("accounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("cf did not return an account list.");
            var discovered = new List<CloudflareAccount>();
            foreach (var account in accounts.EnumerateArray())
            {
                var (id, name) = ReadResource(account, "account");
                if (!discovered.Any(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)))
                    discovered.Add(new CloudflareAccount(id, name));
            }
            return new CloudflareIdentity(true, discovered.OrderBy(account => account.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(account => account.Id, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        catch (JsonException)
        {
            throw new InvalidDataException("cf returned invalid JSON during account discovery.");
        }
    }

    internal async Task<IReadOnlyList<CloudflareZone>> DiscoverZonesAsync(string accountId,
        CancellationToken cancellationToken = default)
    {
        if (Session.ValidateCloudflareAccountId(accountId) is not null)
            throw new InvalidDataException("Select a valid recovery Cloudflare account before discovering zones.");
        const int pageSize = 50;
        var discovered = new List<CloudflareZone>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; ; page++)
        {
            var result = await (run ?? RunAsync)(["zones", "list", "--account-id", accountId,
                "--page", page.ToString(CultureInfo.InvariantCulture), "--per-page", pageSize.ToString(CultureInfo.InvariantCulture)],
                cancellationToken);
            if (result.ExitCode != 0)
                throw new InvalidDataException("cf zone discovery failed. Check CLI authentication, network access, and zone-read permissions for the recovery account.");
            try
            {
                using var document = JsonDocument.Parse(result.Output);
                var zones = document.RootElement;
                if (zones.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("cf did not return a zone list.");
                var previousCount = discovered.Count;
                foreach (var zone in zones.EnumerateArray())
                {
                    var (id, name) = ReadResource(zone, "zone");
                    if (!zone.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object ||
                        !account.TryGetProperty("id", out var owner) || owner.ValueKind != JsonValueKind.String ||
                        !string.Equals(owner.GetString(), accountId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("cf returned a zone outside the selected recovery account or without account ownership.");
                    if (seen.Add(id)) discovered.Add(new CloudflareZone(id, name));
                }
                if (zones.GetArrayLength() < pageSize) break;
                if (discovered.Count == previousCount)
                    throw new InvalidDataException("cf zone pagination did not advance. No partial zone list will be used.");
            }
            catch (JsonException)
            {
                throw new InvalidDataException("cf returned invalid JSON during zone discovery.");
            }
        }
        return discovered.OrderBy(zone => zone.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(zone => zone.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static (string Id, string Name) ReadResource(JsonElement resource, string kind)
    {
        if (resource.ValueKind != JsonValueKind.Object ||
            !resource.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            Session.ValidateCloudflareAccountId(id.GetString()!) is not null ||
            !resource.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()))
            throw new InvalidDataException($"cf returned an invalid {kind} entry.");
        return (id.GetString()!, name.GetString()!);
    }

    internal static ProcessStartInfo Command(IReadOnlyList<string> arguments)
    {
        var command = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
            : new ProcessStartInfo("cf");
        command.UseShellExecute = false;
        if (OperatingSystem.IsWindows())
            foreach (var argument in new[] { "/d", "/c", "cf" }) command.ArgumentList.Add(argument);
        foreach (var argument in arguments) command.ArgumentList.Add(argument);
        // Discovery must use the same vendor-managed credentials as browser login.
        command.Environment.Remove("CLOUDFLARE_API_TOKEN");
        return command;
    }

    private static Task<SetupCommandResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        SetupCommandRunner.RunAsync(Command(arguments), null, "cf", cancellationToken);
}
