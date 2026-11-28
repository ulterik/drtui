using System.Text.Json;
using Drtui;
using Xunit;

namespace Drtui.Tests;

public class CloudflareAccountsTests
{
    [Fact]
    public async Task DiscoveryUsesWhoamiAndReturnsValidatedSortedDistinctAccounts()
    {
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            Assert.Equal(new[] { "auth", "whoami" }, arguments);
            return Task.FromResult(new SetupCommandResult(0, JsonSerializer.Serialize(new
            {
                authenticated = true,
                tokenValid = true,
                accounts = new[]
                {
                    new { id = new string('b', 32), name = "Z account" },
                    new { id = new string('a', 32), name = "A account" },
                    new { id = new string('A', 32), name = "Duplicate" }
                }
            })));
        });
        var identity = await accounts.DiscoverAsync();
        Assert.True(identity.Authenticated);
        Assert.Equal(new[] { new string('a', 32), new string('b', 32) }, identity.Accounts.Select(account => account.Id));
    }

    [Theory]
    [InlineData("""{"authenticated":false,"error":"Not logged in"}""")]
    [InlineData("""{"authenticated":true,"tokenValid":false,"accounts":[]}""")]
    public async Task MissingOrExpiredCredentialsRequireLoginEvenWithASuccessExitCode(string response)
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0, response)));
        var identity = await accounts.DiscoverAsync();
        Assert.False(identity.Authenticated);
        Assert.Empty(identity.Accounts);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"authenticated":"true"}""")]
    [InlineData("""{"authenticated":true,"accounts":[]}""")]
    [InlineData("""{"authenticated":true,"tokenValid":"true","accounts":[]}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true,"accounts":{}}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true,"accounts":[null]}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true,"accounts":[{"id":"invalid","name":"Account"}]}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true,"accounts":[{"id":123,"name":"Account"}]}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true,"accounts":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":""}]}""")]
    [InlineData("""{"authenticated":true,"tokenValid":true,"accounts":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":123}]}""")]
    public async Task InvalidResponsesFailExplicitlyWithoutLeakingRawOutput(string response)
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0, response)));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => accounts.DiscoverAsync());
        Assert.StartsWith("cf ", error.Message);
        Assert.DoesNotContain(response, error.Message);
    }

    [Fact]
    public async Task CommandFailureDoesNotBecomeAnEmptyAccountListOrExposeCommandOutput()
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(1, "private CLI output")));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => accounts.DiscoverAsync());
        Assert.Contains("discovery failed", error.Message);
        Assert.DoesNotContain("private CLI output", error.Message);
    }

    [Fact]
    public async Task EmptyAccountListIsDistinctFromMissingAuthentication()
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0,
            """{"authenticated":true,"tokenValid":true,"accounts":[]}""")));
        var identity = await accounts.DiscoverAsync();
        Assert.True(identity.Authenticated);
        Assert.Empty(identity.Accounts);
    }

    [Fact]
    public async Task R2DiscoveryListsBucketsAndObjectKeysUsingTheSelectedAccount()
    {
        var accountId = new string('a', 32);
        var calls = new List<string[]>();
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls.Add(arguments.ToArray());
            return Task.FromResult(arguments[0] switch
            {
                "r2" when arguments[1] == "buckets" => new SetupCommandResult(0,
                    """{"buckets":[{"name":"coolify-backups"},{"name":"database-backups"}]}"""),
                "r2" => new SetupCommandResult(0,
                    """{"objects":[{"key":"recovery/manifest.json"},{"key":"recovery/state.tar.zst"}],"truncated":false}"""),
                _ => throw new InvalidOperationException("Unexpected command.")
            });
        });

        var buckets = await accounts.DiscoverR2BucketsAsync(accountId);
        var objects = await accounts.DiscoverR2ObjectsAsync(accountId, "coolify-backups");

        Assert.Equal(new[] { "coolify-backups", "database-backups" }, buckets.Select(bucket => bucket.Name));
        Assert.Equal(new[] { "recovery/manifest.json", "recovery/state.tar.zst" }, objects.Select(item => item.Key));
        Assert.Equal(new[] { "r2", "buckets", "list" }, calls[0]);
        Assert.Equal(new[] { "r2", "objects", "list", "--bucket-name", "coolify-backups" }, calls[1]);
    }

    [Fact]
    public async Task R2BucketCreationUsesSelectedAccountAndVerifiesTheNewBucket()
    {
        var accountId = new string('a', 32);
        var calls = new List<string[]>();
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls.Add(arguments.ToArray());
            return Task.FromResult(arguments[2] switch
            {
                "create" => new SetupCommandResult(0, ""),
                "list" => new SetupCommandResult(0, """{"buckets":[{"name":"new-backups"}]}"""),
                _ => throw new InvalidOperationException("Unexpected command.")
            });
        });

        var bucket = await accounts.CreateR2BucketAsync(accountId, "new-backups");

        Assert.Equal("new-backups", bucket.Name);
        Assert.Equal(new[] { "r2", "buckets", "create", "--name", "new-backups" }, calls[0]);
        Assert.Equal(new[] { "r2", "buckets", "list" }, calls[1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("-invalid")]
    [InlineData("invalid-")]
    [InlineData("Uppercase")]
    [InlineData("contains_underscore")]
    [InlineData("contains space")]
    public async Task R2BucketCreationRejectsInvalidNamesBeforeCallingCf(string name)
    {
        var accounts = new CloudflareAccounts((_, _) =>
            throw new InvalidOperationException("Invalid bucket names must not invoke cf."));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            accounts.CreateR2BucketAsync(new string('a', 32), name));
    }

    [Theory]
    [InlineData("""{"buckets":[{"name":""}]}""", true)]
    [InlineData("""{"objects":[{"key":""}]}""", false)]
    public async Task R2DiscoveryRejectsInvalidEntries(string response, bool bucketResponse)
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0, response)));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => bucketResponse
            ? accounts.DiscoverR2BucketsAsync(new string('a', 32))
            : accounts.DiscoverR2ObjectsAsync(new string('a', 32), "backups"));
        Assert.Contains("invalid R2", error.Message);
        Assert.DoesNotContain(response, error.Message);
    }

    [Fact]
    public async Task R2ObjectDiscoveryRejectsTruncatedListsInsteadOfOfferingPartialResults()
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0,
            """{"objects":[{"key":"state.tar.zst"}],"truncated":true}""")));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            accounts.DiscoverR2ObjectsAsync(new string('a', 32), "backups"));
        Assert.Contains("partial", error.Message);
    }

    [Fact]
    public void R2CommandsUseSelectedAccountWithoutInheritingTheBootstrapToken()
    {
        var accountId = new string('b', 32);
        var command = CloudflareAccounts.Command(["r2", "buckets", "list"], accountId);
        Assert.Equal(accountId, command.Environment["CLOUDFLARE_ACCOUNT_ID"]);
        Assert.False(command.Environment.ContainsKey("CLOUDFLARE_API_TOKEN"));
    }

    [Fact]
    public async Task CancellationIsPassedToTheCliRunner()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var accounts = new CloudflareAccounts((_, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Cancellation was ignored.");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accounts.DiscoverAsync(cancellation.Token));
    }

    [Fact]
    public void DiscoveryAndLoginUseTheSameWindowsShimAndExcludeTheBootstrapToken()
    {
        var discovery = CloudflareAccounts.Command(["auth", "whoami"]);
        var login = PlanSetupWizard.LoginCommand("cf");
        Assert.Equal(login.FileName, discovery.FileName);
        var prefix = OperatingSystem.IsWindows() ? new[] { "/d", "/c", "cf" } : [];
        Assert.Equal(prefix.Concat(["auth", "whoami"]), discovery.ArgumentList);
        Assert.Equal(prefix.Concat(["auth", "login"]), login.ArgumentList);
        Assert.False(discovery.UseShellExecute);
        Assert.False(discovery.Environment.ContainsKey("CLOUDFLARE_API_TOKEN"));
        Assert.False(login.Environment.ContainsKey("CLOUDFLARE_API_TOKEN"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(51)]
    [InlineData(100)]
    public async Task ZoneDiscoveryScopesEveryPageToTheRecoveryAccountAndDoesNotTruncateAtPageBoundaries(int count)
    {
        var accountId = new string('a', 32);
        var calls = 0;
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls++;
            Assert.Equal(new[] { "zones", "list", "--account-id", accountId, "--page", calls.ToString(), "--per-page", "50" },
                arguments);
            return Task.FromResult(new SetupCommandResult(0, JsonSerializer.Serialize(
                Enumerable.Range(1, count).Skip((calls - 1) * 50).Take(50).Select(index => new
                {
                    id = index.ToString("x32"), name = $"zone{index:D3}.example.com", account = new { id = accountId }
                }))));
        });
        var zones = await accounts.DiscoverZonesAsync(accountId);
        Assert.Equal(count, zones.Count);
        Assert.Equal(count / 50 + 1, calls);
        Assert.Equal(Enumerable.Range(1, count).Select(index => index.ToString("x32")), zones.Select(zone => zone.Id));
    }

    [Fact]
    public async Task ZoneDiscoveryDeduplicatesAndSortsByDomainName()
    {
        var accountId = new string('a', 32);
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0,
            JsonSerializer.Serialize(new[]
            {
                new { id = new string('b', 32), name = "z.example.com", account = new { id = accountId } },
                new { id = new string('c', 32), name = "a.example.com", account = new { id = accountId } },
                new { id = new string('B', 32), name = "duplicate.example.com", account = new { id = accountId } }
            }))));
        var zones = await accounts.DiscoverZonesAsync(accountId);
        Assert.Equal(new[] { "a.example.com", "z.example.com" }, zones.Select(zone => zone.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("account; command")]
    public async Task ZoneDiscoveryRejectsInvalidAccountIdsBeforeStartingTheCli(string accountId)
    {
        var accounts = new CloudflareAccounts((_, _) => throw new InvalidOperationException("No CLI command should run."));
        await Assert.ThrowsAsync<InvalidDataException>(() => accounts.DiscoverZonesAsync(accountId));
    }

    [Theory]
    [InlineData("malformed private output")]
    [InlineData("{}")]
    [InlineData("""{"result":[]}""")]
    [InlineData("[null]")]
    [InlineData("""[{"id":"invalid","name":"example.com","account":{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}]""")]
    [InlineData("""[{"id":123,"name":"example.com","account":{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}]""")]
    [InlineData("""[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"","account":{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}]""")]
    [InlineData("""[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":123,"account":{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}]""")]
    [InlineData("""[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"example.com"}]""")]
    [InlineData("""[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"example.com","account":null}]""")]
    [InlineData("""[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"example.com","account":{"id":123}}]""")]
    [InlineData("""[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"example.com","account":{"id":"cccccccccccccccccccccccccccccccc"}}]""")]
    public async Task ZoneDiscoveryRejectsInvalidEntriesAndCrossAccountZonesWithoutLeakingRawOutput(string response)
    {
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(new SetupCommandResult(0, response)));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => accounts.DiscoverZonesAsync(new string('a', 32)));
        Assert.StartsWith("cf ", error.Message);
        Assert.DoesNotContain(response, error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLaterPagesOrRepeatedPagesNeverProduceASuccessfulPartialZoneList(bool repeated)
    {
        var accountId = new string('a', 32);
        var page = JsonSerializer.Serialize(Enumerable.Range(1, 50).Select(index => new
        {
            id = index.ToString("x32"), name = $"zone{index}.example.com", account = new { id = accountId }
        }));
        var calls = 0;
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(++calls == 1 || repeated
            ? new SetupCommandResult(0, page) : new SetupCommandResult(1, "private CLI error")));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => accounts.DiscoverZonesAsync(accountId));
        Assert.Equal(2, calls);
        Assert.Contains(repeated ? "pagination did not advance" : "zone discovery failed", error.Message);
        Assert.DoesNotContain("private CLI error", error.Message);
    }

    [Fact]
    public async Task ZoneDiscoveryPassesCancellationToTheCliRunner()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var accounts = new CloudflareAccounts((_, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Cancellation was ignored.");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            accounts.DiscoverZonesAsync(new string('a', 32), cancellation.Token));
    }
}
