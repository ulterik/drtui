using System.Text.Json;
using Drtui;
using Xunit;

namespace Drtui.Tests;

public class PilotLightCliTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
    private static string CoolifyPlan => Path.Combine(Root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml");

    private static string NewDraftRoot() =>
        Path.Combine(Path.GetTempPath(), "drtui-cli-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task InitDerivesCloudflareDefaultsAndMakesStatusAndDryRunTestPassWithoutSnapshotHashes()
    {
        var draftRoot = NewDraftRoot();
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);
        var env = DrEnvironment.FromValue("LOCAL");
        try
        {
            var init = await PilotLightCli.RunAsync(
                ["init", CoolifyPlan,
                 "--account", accountId,
                 "--zone", zoneId,
                 "--hosting", "hetzner",
                 "--region", "ash",
                 "--size", "cpx31",
                 "--image", "ubuntu-24.04-20260101",
                 "--draft-root", draftRoot,
                 "--json"],
                env,
                toolExists: _ => true,
                readEnvironment: _ => null);

            Assert.Equal(0, init.ExitCode);
            using var initJson = JsonDocument.Parse(init.Output);
            Assert.True(initJson.RootElement.GetProperty("ready").GetBoolean());
            var savedDraft = initJson.RootElement.GetProperty("savedDraft").GetString()!;
            Assert.True(File.Exists(savedDraft));

            // Verify auto-derived R2 endpoint and Secrets Store account ID were persisted in the draft
            var loaded = new Session(PlanLoader.Load(savedDraft));
            Assert.Equal(JsonSerializer.Serialize($"https://{accountId}.r2.cloudflarestorage.com"), loaded.Inputs["r2_endpoint"]);
            Assert.Equal(accountId, loaded.Vaults["recovery_secrets"].AccountId);

            // Status should report ready (exit 0) without demanding per-backup URIs/SHA-256s or CLOUDFLARE_API_TOKEN
            var status = await PilotLightCli.RunAsync(
                ["status", CoolifyPlan, "--draft-root", draftRoot],
                env,
                toolExists: _ => true,
                readEnvironment: _ => null);

            Assert.Equal(0, status.ExitCode);
            Assert.Contains("Config:    OK", status.Output);
            Assert.Contains("Tools:     OK", status.Output);
            Assert.Contains("Auth:      OK", status.Output);
            Assert.Contains("resolved at test/failover time", status.Output);

            // Dry-run test should validate the DAG and support --to prefix execution
            var testPrefix = await PilotLightCli.RunAsync(
                ["test", CoolifyPlan, "--dry-run", "--to", "fetch_secrets", "--draft-root", draftRoot, "--json"],
                env,
                toolExists: _ => true,
                readEnvironment: _ => null);

            Assert.Equal(0, testPrefix.ExitCode);
            using var testJson = JsonDocument.Parse(testPrefix.Output);
            Assert.True(testJson.RootElement.GetProperty("ok").GetBoolean());
            var stepIds = testJson.RootElement.GetProperty("steps").EnumerateArray()
                .Select(s => s.GetProperty("id").GetString()).ToArray();
            Assert.Equal(new[] { "initialize_secrets", "fetch_secrets" }, stepIds);
        }
        finally
        {
            if (Directory.Exists(draftRoot)) Directory.Delete(draftRoot, true);
        }
    }

    [Fact]
    public async Task FailoverDryRunRequiresRecoverySnapshotInputsWhileLiveFailoverEnforcesRemoteAndForce()
    {
        var draftRoot = NewDraftRoot();
        var accountId = new string('1', 32);
        var zoneId = new string('2', 32);
        var hash = new string('f', 64);
        try
        {
            await PilotLightCli.RunAsync(
                ["init", CoolifyPlan,
                 "--account", accountId,
                 "--zone", zoneId,
                 "--hosting", "hetzner",
                 "--region", "ash",
                 "--size", "cpx31",
                 "--image", "ubuntu-24.04-20260101",
                 "--draft-root", draftRoot],
                DrEnvironment.FromValue("LOCAL"),
                toolExists: _ => true,
                readEnvironment: _ => "token");

            // Failover dry-run without snapshot inputs must fail
            var missingSnapshots = await PilotLightCli.RunAsync(
                ["failover", CoolifyPlan, "--dry-run", "--draft-root", draftRoot, "--json"],
                DrEnvironment.FromValue("LOCAL"),
                toolExists: _ => true,
                readEnvironment: _ => "token");

            Assert.Equal(1, missingSnapshots.ExitCode);
            using var missingJson = JsonDocument.Parse(missingSnapshots.Output);
            var missing = missingJson.RootElement.GetProperty("missing").EnumerateArray()
                .Select(e => e.GetString()).ToArray();
            Assert.Contains("coolify_state_uri", missing);
            Assert.Contains("coolify_state_sha256", missing);

            // Failover dry-run WITH snapshot inputs passes
            var readyFailover = await PilotLightCli.RunAsync(
                ["failover", CoolifyPlan, "--dry-run",
                 "--set", "coolify_state_uri=s3://backups/state-2026.tar.zst",
                 "--set", $"coolify_state_sha256={hash}",
                 "--set", "recovery_manifest_uri=s3://backups/manifest-2026.json",
                 "--set", $"recovery_manifest_sha256={hash}",
                 "--draft-root", draftRoot, "--json"],
                DrEnvironment.FromValue("LOCAL"),
                toolExists: _ => true,
                readEnvironment: _ => "token");

            Assert.Equal(0, readyFailover.ExitCode);

            // Live failover in LOCAL is rejected
            var localLive = await PilotLightCli.RunAsync(
                ["failover", CoolifyPlan, "--force", "--draft-root", draftRoot, "--json"],
                DrEnvironment.FromValue("LOCAL"),
                toolExists: _ => true,
                readEnvironment: _ => "token");

            Assert.Equal(1, localLive.ExitCode);
            Assert.Contains("DR_ERR_01", localLive.Output);

            // Live failover in REMOTE without --force is rejected
            var remoteNoForce = await PilotLightCli.RunAsync(
                ["failover", CoolifyPlan, "--draft-root", draftRoot, "--json"],
                DrEnvironment.FromValue("REMOTE"),
                toolExists: _ => true,
                readEnvironment: _ => "token");

            Assert.Equal(1, remoteNoForce.ExitCode);
            Assert.Contains("DR_ERR_04", remoteNoForce.Output);
        }
        finally
        {
            if (Directory.Exists(draftRoot)) Directory.Delete(draftRoot, true);
        }
    }

    [Fact]
    public async Task RollbackDryRunListsTransactionalStepsInReverseOrder()
    {
        var draftRoot = NewDraftRoot();
        try
        {
            var rollback = await PilotLightCli.RunAsync(
                ["rollback", CoolifyPlan, "--dry-run", "--draft-root", draftRoot, "--json"],
                DrEnvironment.FromValue("LOCAL"));

            Assert.Equal(0, rollback.ExitCode);
            using var json = JsonDocument.Parse(rollback.Output);
            var steps = json.RootElement.GetProperty("steps").EnumerateArray()
                .Select(s => s.GetProperty("id").GetString()).ToArray();
            Assert.NotEmpty(steps);
            Assert.Equal("provision_target", steps[^1]);
        }
        finally
        {
            if (Directory.Exists(draftRoot)) Directory.Delete(draftRoot, true);
        }
    }
}
