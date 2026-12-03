using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Drtui;

internal sealed record CloudflareAccount(string Id, string Name);
internal sealed record CloudflareZone(string Id, string Name);
internal sealed record CloudflareR2Bucket(string Name);
internal sealed record CloudflareR2Object(string Key);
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

    internal async Task<IReadOnlyList<CloudflareR2Bucket>> DiscoverR2BucketsAsync(string accountId,
        CancellationToken cancellationToken = default)
    {
        ValidateR2AccountId(accountId);
        var result = await RunWithAccountAsync(["r2", "buckets", "list"], cancellationToken, accountId);
        if (result.ExitCode != 0)
            throw new InvalidDataException("cf R2 bucket discovery failed. Check CLI authentication, network access, and R2 read permissions for the selected account.");
        using var document = ParseR2Json(result.Output, "buckets");
        var buckets = ReadCollection(document.RootElement, "buckets", "bucket");
        var discovered = new List<CloudflareR2Bucket>();
        foreach (var bucket in buckets)
        {
            if (bucket.ValueKind != JsonValueKind.Object ||
                !bucket.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(name.GetString()))
                throw new InvalidDataException("cf returned an invalid R2 bucket entry.");
            var value = name.GetString()!;
            if (!discovered.Any(item => string.Equals(item.Name, value, StringComparison.Ordinal)))
                discovered.Add(new CloudflareR2Bucket(value));
        }
        return discovered.OrderBy(bucket => bucket.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal async Task<IReadOnlyList<string>> DiscoverDomainsAsync(string accountId, string zoneId,
        CancellationToken cancellationToken = default)
    {
        if (Session.ValidateCloudflareAccountId(zoneId) is not null)
            throw new InvalidDataException("Select a valid Cloudflare zone before discovering recovery domains.");
        var zone = (await DiscoverZonesAsync(accountId, cancellationToken))
            .FirstOrDefault(item => string.Equals(item.Id, zoneId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("The selected zone is not accessible in the recovery Cloudflare account.");
        return await DiscoverDomainsForZoneAsync(accountId, zone, cancellationToken);
    }

    internal async Task<IReadOnlyList<string>> DiscoverAccountDomainsAsync(string accountId,
        CancellationToken cancellationToken = default)
    {
        var zones = await DiscoverZonesAsync(accountId, cancellationToken);
        if (zones.Count == 0) return [];

        using var gate = new SemaphoreSlim(4);
        var tasks = zones.Select(async zone =>
        {
            await gate.WaitAsync(cancellationToken);
            try { return await DiscoverDomainsForZoneAsync(accountId, zone, cancellationToken); }
            finally { gate.Release(); }
        });

        var perZone = await Task.WhenAll(tasks);
        var all = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in perZone)
            foreach (var domain in list)
                all.Add(domain);
        return all.ToArray();
    }

    private async Task<IReadOnlyList<string>> DiscoverDomainsForZoneAsync(string accountId, CloudflareZone zone,
        CancellationToken cancellationToken)
    {
        var zoneName = zone.Name.TrimEnd('.').ToLowerInvariant();
        if (HostsFileManager.ValidateHostname(zoneName) is not null)
            throw new InvalidDataException("cf returned an invalid zone hostname.");

        const int pageSize = 50;
        var seenRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var domains = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; ; page++)
        {
            var result = await RunWithAccountAsync(
                ["dns", "records", "list", "--zone", zone.Id, "--page",
                    page.ToString(CultureInfo.InvariantCulture), "--per-page", pageSize.ToString(CultureInfo.InvariantCulture)],
                cancellationToken, accountId);
            if (result.ExitCode != 0)
                throw new InvalidDataException("cf domain discovery failed. Check CLI authentication, network access, and DNS-read permissions.");
            try
            {
                using var document = JsonDocument.Parse(result.Output);
                var records = document.RootElement;
                if (records.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("cf did not return a DNS record list.");
                var previousCount = seenRecords.Count;
                foreach (var record in records.EnumerateArray())
                {
                    var (id, name) = ReadResource(record, "DNS record");
                    if (!record.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("cf returned a DNS record without its type.");
                    seenRecords.Add(id);
                    if (type.GetString() is not ("A" or "AAAA" or "CNAME")) continue;
                    var hostname = name.TrimEnd('.').ToLowerInvariant();
                    var domainToCheck = HostsFileManager.IsWildcardDomain(hostname) ? hostname[2..] : hostname;
                    if (!(domainToCheck == zoneName || domainToCheck.EndsWith("." + zoneName, StringComparison.Ordinal)))
                        throw new InvalidDataException("cf returned an invalid DNS hostname or a hostname outside the selected zone.");
                    if (IsUnderscoreServiceRecord(domainToCheck)) continue;
                    if (HostsFileManager.ValidateDomainEntry(hostname) is not null)
                        throw new InvalidDataException("cf returned an invalid DNS hostname or a hostname outside the selected zone.");
                    domains.Add(hostname);
                }
                if (records.GetArrayLength() < pageSize) break;
                if (seenRecords.Count == previousCount)
                    throw new InvalidDataException("cf DNS pagination did not advance. No partial domain list will be used.");
            }
            catch (JsonException)
            {
                throw new InvalidDataException("cf returned invalid JSON during domain discovery.");
            }
        }
        return domains.ToArray();
    }

    internal async Task<CloudflareR2Bucket> CreateR2BucketAsync(string accountId, string bucketName,
        CancellationToken cancellationToken = default)
    {
        ValidateR2AccountId(accountId);
        if (ValidateR2BucketName(bucketName) is { } issue)
            throw new InvalidDataException(issue);
        var result = await RunWithAccountAsync(["r2", "buckets", "create", "--name", bucketName],
            cancellationToken, accountId);
        if (result.ExitCode != 0)
            throw new InvalidDataException("cf R2 bucket creation failed. Check account permissions, the bucket name, and network access.");
        var buckets = await DiscoverR2BucketsAsync(accountId, cancellationToken);
        return buckets.FirstOrDefault(bucket => string.Equals(bucket.Name, bucketName, StringComparison.Ordinal)) ??
            throw new InvalidDataException("cf completed the R2 bucket creation command, but the new bucket was not present in the subsequent account listing.");
    }

    internal static string? ValidateR2BucketName(string bucketName) =>
        bucketName.Length is < 3 or > 63 ||
        !IsAsciiAlphaNumeric(bucketName[0]) ||
        !IsAsciiAlphaNumeric(bucketName[^1]) ||
        bucketName.Any(character => !IsAsciiAlphaNumeric(character) && character != '-') ||
        bucketName.Any(character => character is >= 'A' and <= 'Z')
            ? "Bucket names must be 3-63 lowercase letters, numbers, or hyphens, and start and end with a letter or number."
            : null;

    private static bool IsAsciiAlphaNumeric(char character) =>
        character is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static bool IsUnderscoreServiceRecord(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253) return false;
        var labels = domain.Split('.');
        var hasUnderscoreLabel = false;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63) return false;
            if (label[0] == '_') hasUnderscoreLabel = true;
            foreach (var ch in label)
                if (!IsAsciiAlphaNumeric(ch) && ch is not ('-' or '_')) return false;
        }
        return hasUnderscoreLabel;
    }

    internal async Task<IReadOnlyList<CloudflareR2Object>> DiscoverR2ObjectsAsync(string accountId, string bucketName,
        CancellationToken cancellationToken = default) =>
        await DiscoverR2ObjectsAsync(accountId, bucketName, perPage: null, cancellationToken);

    internal async Task<IReadOnlyList<CloudflareR2Object>> DiscoverR2ObjectsAsync(string accountId, string bucketName,
        int? perPage, CancellationToken cancellationToken = default)
    {
        ValidateR2AccountId(accountId);
        if (string.IsNullOrWhiteSpace(bucketName) || bucketName.Any(char.IsControl))
            throw new InvalidDataException("Select a valid R2 bucket before discovering its objects.");
        var arguments = new List<string> { "r2", "buckets", "objects", "list", "--bucket-name", bucketName };
        if (perPage is > 0)
        {
            arguments.Add("--per-page");
            arguments.Add(perPage.Value.ToString(CultureInfo.InvariantCulture));
        }
        var result = await RunWithAccountAsync(arguments, cancellationToken, accountId);
        if (result.ExitCode != 0)
            throw new InvalidDataException("cf R2 object discovery failed. Check CLI authentication, network access, and object-read permissions for the selected account and bucket.");
        using var document = ParseR2Json(result.Output, "objects");
        if (perPage is null && HasTruncatedCollection(document.RootElement))
            throw new InvalidDataException("cf returned a partial R2 object list. Use manual entry or retry after narrowing the bucket contents.");
        var objects = ReadCollection(document.RootElement, "objects", "object");
        var discovered = new List<CloudflareR2Object>();
        foreach (var item in objects)
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(key.GetString()) || key.GetString()!.Any(char.IsControl))
                throw new InvalidDataException("cf returned an invalid R2 object entry.");
            var value = key.GetString()!;
            if (!discovered.Any(existing => string.Equals(existing.Key, value, StringComparison.Ordinal)))
                discovered.Add(new CloudflareR2Object(value));
        }
        return discovered.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Key, StringComparer.Ordinal).ToArray();
    }

    internal async Task<(int BucketCount, string? SampledBucket)> VerifyR2AccessAsync(
        string accountId,
        string? targetBucket = null,
        CancellationToken cancellationToken = default)
    {
        var buckets = await DiscoverR2BucketsAsync(accountId, cancellationToken);
        if (buckets.Count == 0)
            return (0, null);

        string bucketToCheck;
        if (!string.IsNullOrWhiteSpace(targetBucket))
        {
            if (!buckets.Any(b => string.Equals(b.Name, targetBucket, StringComparison.Ordinal)))
                throw new InvalidDataException($"Configured R2 bucket '{targetBucket}' was not found in the selected Cloudflare account.");
            bucketToCheck = targetBucket;
        }
        else
        {
            bucketToCheck = buckets[0].Name;
        }

        await DiscoverR2ObjectsAsync(accountId, bucketToCheck, perPage: 1, cancellationToken);
        return (buckets.Count, bucketToCheck);
    }

    private static void ValidateR2AccountId(string accountId)
    {
        if (Session.ValidateCloudflareAccountId(accountId) is not null)
            throw new InvalidDataException("Choose a valid Cloudflare account before discovering R2 resources.");
    }

    private static JsonDocument ParseR2Json(string output, string resource)
    {
        try { return JsonDocument.Parse(output); }
        catch (JsonException)
        {
            throw new InvalidDataException($"cf returned invalid JSON during R2 {resource} discovery.");
        }
    }

    private static IReadOnlyList<JsonElement> ReadCollection(JsonElement root, string property, string kind)
    {
        var collection = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty(property, out collection))
            {
                if (!root.TryGetProperty("result", out collection))
                    throw new InvalidDataException($"cf did not return an R2 {kind} list.");
                if (collection.ValueKind == JsonValueKind.Object &&
                    !collection.TryGetProperty(property, out collection))
                    throw new InvalidDataException($"cf did not return an R2 {kind} list.");
            }
        }
        if (collection.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"cf did not return an R2 {kind} list.");
        return collection.EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    private static bool HasTruncatedCollection(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("truncated", out var truncated) &&
            truncated.ValueKind == JsonValueKind.True) return true;
        return root.TryGetProperty("result", out var result) &&
            result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("truncated", out truncated) &&
            truncated.ValueKind == JsonValueKind.True;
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

    internal static ProcessStartInfo Command(IReadOnlyList<string> arguments, string? accountId = null)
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
        if (accountId is not null) command.Environment["CLOUDFLARE_ACCOUNT_ID"] = accountId;
        return command;
    }

    private static Task<SetupCommandResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        SetupCommandRunner.RunAsync(Command(arguments), null, "cf", cancellationToken);

    private Task<SetupCommandResult> RunWithAccountAsync(IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, string accountId) =>
        run is null
            ? SetupCommandRunner.RunAsync(Command(arguments, accountId), null, "cf", cancellationToken)
            : run(arguments, cancellationToken);
}
