using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drtui;
using Spectre.Console;
using Xunit;

namespace Drtui.Tests;

[Collection("Interactive startup")]
public class WetRunTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
    private static string CoolifyPlan => Path.Combine(Root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml");

    private static string NewTempDir(string prefix) =>
        Path.Combine(Path.GetTempPath(), $"drtui-{prefix}-{Guid.NewGuid():N}");

    private static string Sha256Hex(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static string SampleManifestJson(params string[] hostnames)
    {
        var routes = hostnames.Select(h => new
        {
            hostname = h,
            service = "http://127.0.0.1:8080",
            healthPath = "/health",
            expectedStatus = 200
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            apiVersion = "drtui.io/recovery-inventory/v1alpha1",
            workloads = new[]
            {
                new
                {
                    id = "web",
                    kind = "application",
                    source = new
                    {
                        repository = "acme/web",
                        commit = new string('a', 40),
                        composeFiles = new[] { "docker-compose.yml" },
                        service = "web"
                    }
                }
            },
            routes
        });
    }

    [Fact]
    public void HostsFileManagerAppliesReplacesAndRevertsOnlyManagedBlock()
    {
        var tempDir = NewTempDir("hosts");
        Directory.CreateDirectory(tempDir);
        var hostsPath = Path.Combine(tempDir, "hosts");
        try
        {
            var original = "# Local hosts\n127.0.0.1 localhost\n";
            File.WriteAllText(hostsPath, original);

            var applied = HostsFileManager.Apply("coolify-s3-cloudflare", "203.0.113.42", ["app.example.com", "api.example.com"], hostsPath);
            Assert.True(applied.Applied);
            Assert.Equal("203.0.113.42", applied.IpAddress);
            Assert.Equal(new[] { "app.example.com", "api.example.com" }, applied.Hostnames);

            var entries = HostsFileManager.ReadManagedEntries("coolify-s3-cloudflare", hostsPath);
            Assert.Equal(2, entries.Count);
            Assert.Equal("203.0.113.42", entries[0].IpAddress);
            Assert.Equal("app.example.com", entries[0].Hostname);

            // Re-applying with a new IP replaces the block without duplicating it
            var updated = HostsFileManager.Apply("coolify-s3-cloudflare", "198.51.100.10", ["app.example.com"], hostsPath);
            Assert.True(updated.Applied);
            var afterUpdate = File.ReadAllText(hostsPath);
            Assert.DoesNotContain("203.0.113.42", afterUpdate);
            Assert.Contains("198.51.100.10 app.example.com", afterUpdate);
            Assert.Contains("127.0.0.1 localhost", afterUpdate);

            // Reverting removes only the managed block and restores original content
            var reverted = HostsFileManager.Revert("coolify-s3-cloudflare", hostsPath);
            Assert.True(reverted.Reverted);
            Assert.True(reverted.HadEntries);
            Assert.Equal(original, File.ReadAllText(hostsPath));
            Assert.Empty(HostsFileManager.ReadManagedEntries("coolify-s3-cloudflare", hostsPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void HostsFileManagerRejectsInvalidIpAndHostnameInjection()
    {
        var tempDir = NewTempDir("hosts-invalid");
        var hostsPath = Path.Combine(tempDir, "hosts");
        Assert.Throws<InvalidDataException>(() =>
            HostsFileManager.Apply("coolify-s3-cloudflare", "not-an-ip", ["app.example.com"], hostsPath));
        Assert.Throws<InvalidDataException>(() =>
            HostsFileManager.Apply("coolify-s3-cloudflare", "203.0.113.42", ["bad host\n1.2.3.4 evil.com"], hostsPath));
        Assert.Throws<InvalidDataException>(() =>
            HostsFileManager.Apply("INVALID PLAN!", "203.0.113.42", ["app.example.com"], hostsPath));
    }

    [Fact]
    public void PartitionStepsExcludesPublicDnsAndTunnelCutoverSteps()
    {
        var plan = PlanLoader.Load(CoolifyPlan);
        var (wetSteps, skipped) = WetRunRunner.PartitionSteps(plan);

        Assert.Contains("provision_target", wetSteps);
        Assert.Contains("restore_databases", wetSteps);
        Assert.Contains("deploy_services", wetSteps);
        Assert.Contains("verify_applications", wetSteps);

        Assert.DoesNotContain("create_tunnel", wetSteps);
        Assert.DoesNotContain("sync_dns", wetSteps);
        Assert.DoesNotContain("verify_dns", wetSteps);

        Assert.Contains("create_tunnel", skipped);
        Assert.Contains("sync_dns", skipped);
        Assert.Contains("verify_dns", skipped);
    }

    [Fact]
    public void ParseProvisionOutputSupportsHetznerAndDigitalOcean()
    {
        var hetznerJson = """{"server":{"id":98765,"public_net":{"ipv4":{"ip":"203.0.113.77"}}}}""";
        var (hId, hIp) = WetRunRunner.ParseProvisionOutput("hetzner", hetznerJson);
        Assert.Equal("98765", hId);
        Assert.Equal("203.0.113.77", hIp);

        var doJson = """[{"id":12345,"networks":{"v4":[{"ip_address":"10.0.0.5","type":"private"},{"ip_address":"198.51.100.88","type":"public"}]}}]""";
        var (dId, dIp) = WetRunRunner.ParseProvisionOutput("digitalocean", doJson);
        Assert.Equal("12345", dId);
        Assert.Equal("198.51.100.88", dIp);

        var destroyDo = WetRunRunner.BuildDestroyCommand("digitalocean", "doctl", "12345");
        Assert.Equal("doctl", destroyDo.FileName);
        Assert.Equal(new[] { "compute", "droplet", "delete", "12345", "--force" }, destroyDo.ArgumentList.ToArray());
    }

    [Fact]
    public async Task CliWetRunProvisionsRestoresUpdatesHostsAndTeardownCleansUp()
    {
        var tempDir = NewTempDir("wetrun-cli");
        var draftRoot = Path.Combine(tempDir, "drafts");
        var stateRoot = Path.Combine(tempDir, "state");
        var hostsPath = Path.Combine(tempDir, "hosts");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\n");

        var stateContent = "fake-coolify-state-archive";
        var manifestContent = SampleManifestJson("app.acme.example", "api.acme.example");
        var stateHash = Sha256Hex(stateContent);
        var manifestHash = Sha256Hex(manifestContent);
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);

        var commands = new List<string>();
        Task<SetupCommandResult> FakeRun(System.Diagnostics.ProcessStartInfo start, string? _, string label, CancellationToken __)
        {
            var args = string.Join(' ', start.ArgumentList);
            commands.Add($"{start.FileName} {args}");

            if (start.FileName == "hcloud" && start.ArgumentList.Contains("create"))
                return Task.FromResult(new SetupCommandResult(0, """{"server":{"id":4242,"public_net":{"ipv4":{"ip":"203.0.113.99"}}}}"""));

            if (start.FileName == "hcloud" && start.ArgumentList.Contains("delete"))
                return Task.FromResult(new SetupCommandResult(0, "Server 4242 deleted"));

            // Simulate R2 object downloads via `cf r2 buckets objects get <key> --bucket-name <bucket>`
            if (start.ArgumentList.Contains("objects") && start.ArgumentList.Contains("get"))
            {
                var isManifest = start.ArgumentList.Any(a => a.EndsWith("manifest.json", StringComparison.Ordinal));
                return Task.FromResult(new SetupCommandResult(0, isManifest ? manifestContent : stateContent));
            }

            if (start.ArgumentList.Contains("r2") && start.ArgumentList.Contains("buckets") && start.ArgumentList.Contains("list"))
            {
                return Task.FromResult(new SetupCommandResult(0,
                    start.ArgumentList.Contains("objects")
                        ? """[{"key":"manifest.json"}]"""
                        : """{"buckets":[{"name":"backups"}]}"""));
            }

            return Task.FromResult(new SetupCommandResult(0, "ok"));
        }

        try
        {
            var env = DrEnvironment.FromValue("LOCAL");
            await PilotLightCli.RunAsync(
                ["init", CoolifyPlan,
                 "--account", accountId,
                 "--zone", zoneId,
                 "--hosting", "hetzner",
                 "--region", "ash",
                 "--size", "cpx31",
                 "--image", "debian-12",
                 "--set", """recovery_domains=["saved.acme.example","APP.acme.example","*.acme.example"]""",
                 "--draft-root", draftRoot],
                env,
                toolExists: _ => true);

            // Dry-run test (`drtui test --dry-run`) should surface both concrete and wildcard domains
            var dryTest = await PilotLightCli.RunAsync(
                ["test", CoolifyPlan, "--dry-run", "--draft-root", draftRoot],
                env,
                toolExists: _ => true,
                runCommand: FakeRun);
            Assert.Equal(0, dryTest.ExitCode);
            Assert.Contains("saved.acme.example", dryTest.Output);
            Assert.Contains("*.acme.example", dryTest.Output);
            Assert.Contains("R2 storage preflight: OK", dryTest.Output);

            // If R2 object discovery fails, dry-run must trip and fail instead of silently passing
            var failedR2DryTest = await PilotLightCli.RunAsync(
                ["test", CoolifyPlan, "--dry-run", "--draft-root", draftRoot],
                env,
                toolExists: _ => true,
                runCommand: (start, _, _, _) => Task.FromResult(new SetupCommandResult(
                    start.ArgumentList.Contains("objects") ? 1 : 0,
                    start.ArgumentList.Contains("objects") ? "unknown command" : """{"buckets":[{"name":"backups"}]}""")));
            Assert.Equal(1, failedR2DryTest.ExitCode);
            Assert.Contains("R2 object discovery failed", failedR2DryTest.Output);

            // Wet-run preview (--dry-run)
            var preview = await PilotLightCli.RunAsync(
                ["wet-run", CoolifyPlan, "--dry-run",
                 "--set", "coolify_state_uri=s3://backups/state.tar.zst",
                 "--set", $"coolify_state_sha256={stateHash}",
                 "--set", "recovery_manifest_uri=s3://backups/manifest.json",
                 "--set", $"recovery_manifest_sha256={manifestHash}",
                 "--draft-root", draftRoot,
                 "--hosts-file", hostsPath,
                 "--state-root", stateRoot,
                 "--json"],
                env,
                toolExists: _ => true);

            Assert.Equal(0, preview.ExitCode);
            using (var previewJson = JsonDocument.Parse(preview.Output))
            {
                Assert.True(previewJson.RootElement.GetProperty("ready").GetBoolean());
                Assert.Equal("wet-run-dry-run", previewJson.RootElement.GetProperty("mode").GetString());
                Assert.Equal(new[] { "saved.acme.example", "app.acme.example" },
                    previewJson.RootElement.GetProperty("hosts").EnumerateArray().Select(host => host.GetString()));
                Assert.Equal(new[] { "*.acme.example" },
                    previewJson.RootElement.GetProperty("wildcardDomains").EnumerateArray().Select(host => host.GetString()));
            }

            // Live wet run via `drtui test --wet-run`
            var wetRun = await PilotLightCli.RunAsync(
                ["test", CoolifyPlan, "--wet-run",
                 "--host", "explicit.acme.example",
                 "--set", "coolify_state_uri=s3://backups/state.tar.zst",
                 "--set", $"coolify_state_sha256={stateHash}",
                 "--set", "recovery_manifest_uri=s3://backups/manifest.json",
                 "--set", $"recovery_manifest_sha256={manifestHash}",
                 "--draft-root", draftRoot,
                 "--hosts-file", hostsPath,
                 "--state-root", stateRoot,
                 "--json"],
                env,
                toolExists: _ => true,
                runCommand: FakeRun);

            Assert.Equal(0, wetRun.ExitCode);
            using (var wetJson = JsonDocument.Parse(wetRun.Output))
            {
                Assert.True(wetJson.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("203.0.113.99", wetJson.RootElement.GetProperty("instance").GetProperty("ip").GetString());
                Assert.True(wetJson.RootElement.GetProperty("hostsUpdate").GetProperty("applied").GetBoolean());
                Assert.Equal(new[] { "*.acme.example" },
                    wetJson.RootElement.GetProperty("wildcardDomains").EnumerateArray().Select(host => host.GetString()));
            }

            // Hosts file should point concrete hostnames to 203.0.113.99 and never write a literal wildcard entry
            var hostsText = File.ReadAllText(hostsPath);
            Assert.Contains("203.0.113.99 app.acme.example", hostsText);
            Assert.Contains("203.0.113.99 api.acme.example", hostsText);
            Assert.Contains("203.0.113.99 saved.acme.example", hostsText);
            Assert.Contains("203.0.113.99 explicit.acme.example", hostsText);
            Assert.DoesNotContain("*.acme.example", hostsText);
            Assert.Equal(1, hostsText.Split('\n').Count(line => line == "203.0.113.99 app.acme.example"));
            var record = WetRunState.Load("coolify-s3-cloudflare", stateRoot)!;
            Assert.Equal(new[] { "explicit.acme.example", "saved.acme.example", "app.acme.example", "api.acme.example" },
                record.Hostnames);

            // Status should report the active wet run
            var status = await PilotLightCli.RunAsync(
                ["status", CoolifyPlan, "--draft-root", draftRoot, "--state-root", stateRoot],
                env,
                toolExists: _ => true);
            Assert.Equal(0, status.ExitCode);
            Assert.Contains("Wet Run:   ACTIVE", status.Output);
            Assert.Contains("203.0.113.99", status.Output);

            // Teardown should destroy the standby instance and revert the hosts file
            var teardown = await PilotLightCli.RunAsync(
                ["teardown", CoolifyPlan, "--draft-root", draftRoot, "--state-root", stateRoot, "--json"],
                env,
                toolExists: _ => true,
                runCommand: FakeRun);

            Assert.Equal(0, teardown.ExitCode);
            using (var tdJson = JsonDocument.Parse(teardown.Output))
            {
                Assert.True(tdJson.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(tdJson.RootElement.GetProperty("instanceDestroyed").GetBoolean());
                Assert.True(tdJson.RootElement.GetProperty("hostsReverted").GetBoolean());
            }

            Assert.Contains(commands, c => c.Contains("hcloud server delete 4242", StringComparison.Ordinal));
            Assert.Equal("127.0.0.1 localhost\n", File.ReadAllText(hostsPath));
            Assert.Null(WetRunState.Load("coolify-s3-cloudflare", stateRoot));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task InteractiveGuidedDrillSupportsWetRunConfirmationAndOptionalTeardown()
    {
        var tempDir = NewTempDir("wetrun-guided");
        var draftRoot = Path.Combine(tempDir, "drafts");
        var stateRoot = Path.Combine(tempDir, "state");
        var hostsPath = Path.Combine(tempDir, "hosts");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\n");

        var stateContent = "coolify-state-bytes";
        var manifestContent = SampleManifestJson("demo.acme.example");
        var stateHash = Sha256Hex(stateContent);
        var manifestHash = Sha256Hex(manifestContent);
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);

        // Pre-populate draft with all setup + recovery snapshot inputs so the interactive script stays concise
        var seedSession = new Session(PlanLoader.Load(CoolifyPlan));
        HostingSetup.Configure(seedSession.Plan.Providers["hosting"]!, "hetzner", "hcloud");
        seedSession.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(accountId);
        seedSession.ApplyCloudflareAccountDefaults(accountId);
        seedSession.Inputs["cloudflare_zone_id"] = JsonSerializer.Serialize(zoneId);
        seedSession.Inputs["target_region"] = JsonSerializer.Serialize("ash");
        seedSession.Inputs["target_size"] = JsonSerializer.Serialize("cpx31");
        seedSession.Inputs["target_image"] = JsonSerializer.Serialize("debian-12");
        seedSession.Inputs["coolify_state_uri"] = JsonSerializer.Serialize("s3://backups/state.tar.zst");
        seedSession.Inputs["coolify_state_sha256"] = JsonSerializer.Serialize(stateHash);
        seedSession.Inputs["recovery_manifest_uri"] = JsonSerializer.Serialize("s3://backups/manifest.json");
        seedSession.Inputs["recovery_manifest_sha256"] = JsonSerializer.Serialize(manifestHash);
        PlanStorage.SaveDraft(seedSession, draftRoot);

        var destroyed = false;
        Task<SetupCommandResult> FakeRun(System.Diagnostics.ProcessStartInfo start, string? _, string __, CancellationToken ___)
        {
            if (start.FileName == "hcloud" && start.ArgumentList.Contains("create"))
                return Task.FromResult(new SetupCommandResult(0, """{"server":{"id":7777,"public_net":{"ipv4":{"ip":"203.0.113.55"}}}}"""));
            if (start.FileName == "hcloud" && start.ArgumentList.Contains("delete"))
            {
                destroyed = true;
                return Task.FromResult(new SetupCommandResult(0, "deleted"));
            }
            if (start.ArgumentList.Contains("objects") && start.ArgumentList.Contains("get"))
            {
                var isManifest = start.ArgumentList.Any(a => a.EndsWith("manifest.json", StringComparison.Ordinal));
                return Task.FromResult(new SetupCommandResult(0, isManifest ? manifestContent : stateContent));
            }
            return Task.FromResult(new SetupCommandResult(0, "ok"));
        }

        // Scripted keypresses:
        // 1. Resume saved pilot-light config? Enter (Yes)
        // 2. Scope: Down, Down, Down, Enter (select 4th choice: Wet run)
        // 3. Keep hosting provider hetzner? Enter (Yes)
        // 4. Keep Cloudflare account? Enter (Yes)
        // 5. Keep DNS zone? Enter (Yes)
        // 6. Discover recovery domains now? Enter (No)
        // 7. Keep coolify_state_uri? Enter (Yes)
        // 8. Keep recovery_manifest_uri? Enter (Yes)
        // 9. Keep target_region? Enter (Yes)
        // 10. Keep target_size? Enter (Yes)
        // 11. Keep target_image? Enter (Yes)
        // 12. Start wet run now? Enter (Yes)
        // 13. Have you finished testing the remote standby instance? Enter (Yes)
        // 14. Tear down the standby instance and revert local hosts file now? Enter (Yes)
        var keys = new[]
        {
            ConsoleKey.Enter,
            ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter
        };

        using var writer = new StringWriter();
        var inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(writer)
        });
        inner.Profile.Width = 100;
        var console = DispatchProxy.Create<IAnsiConsole, InteractiveStartupTests.ScriptedConsole>();
        var scripted = (InteractiveStartupTests.ScriptedConsole)console;
        scripted.Inner = inner;
        var input = new InteractiveStartupTests.ScriptedInput(keys);
        scripted.Input = input;

        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            var exitCode = await GuidedDrTest.RunAsync(
                DrEnvironment.FromValue("LOCAL"),
                planPath: CoolifyPlan,
                draftRoot: draftRoot,
                toolExists: _ => true,
                hostsFilePath: hostsPath,
                wetRunStateRoot: stateRoot,
                runCommand: FakeRun);

            Assert.Equal(0, exitCode);
            Assert.Equal(0, input.Remaining);
            Assert.True(destroyed);
            Assert.Equal("127.0.0.1 localhost\n", File.ReadAllText(hostsPath));
            Assert.Null(WetRunState.Load("coolify-s3-cloudflare", stateRoot));

            var output = writer.ToString();
            Assert.Contains("WET RUN READY FOR TESTING", output);
            Assert.Contains("203.0.113.55", output);
            Assert.Contains("demo.acme.example", output);
            Assert.Contains("WET RUN TEARDOWN COMPLETE", output);
        }
        finally
        {
            AnsiConsole.Console = previous;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
