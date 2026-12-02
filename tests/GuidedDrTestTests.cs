using System.Reflection;
using System.Text.Json;
using Drtui;
using Spectre.Console;
using Xunit;

namespace Drtui.Tests;

[Collection("Interactive startup")]
public class GuidedDrTestTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
    private static string CoolifyPlan => Path.Combine(Root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml");

    [Fact]
    public void GroupRecoveryStepsOrganizesCoolifyPlanIntoFourReadablePhases()
    {
        var plan = PlanLoader.Load(CoolifyPlan);
        var phases = GuidedDrTest.GroupRecoverySteps(plan);

        Assert.Equal(4, phases.Count);
        Assert.Equal("Phase 1: Secrets & Auth", phases[0].Title);
        Assert.Equal("Phase 2: Standby Host", phases[1].Title);
        Assert.Equal("Phase 3: Backup & Restore", phases[2].Title);
        Assert.Equal("Phase 4: Apps & Traffic Cutover", phases[3].Title);
        Assert.Contains(phases[0].Steps, s => s.Id == "initialize_secrets");
        Assert.Contains(phases[1].Steps, s => s.Id == "provision_target");
        Assert.Contains(phases[2].Steps, s => s.Id == "restore_databases");
        Assert.Contains(phases[3].Steps, s => s.Id == "verify_dns");

        var prefix = GuidedDrTest.GroupRecoverySteps(plan, "verify_target");
        Assert.Equal(2, prefix.Count);
        Assert.Equal("Phase 2: Standby Host", prefix[1].Title);
    }

    [Fact]
    public void EvaluateStagesTracksSubstepProgressAcrossAllFourStages()
    {
        var session = new Session(PlanLoader.Load(CoolifyPlan));
        var initial = GuidedDrTest.EvaluateStages(session, session.Check(_ => true));
        Assert.Equal(4, initial.Count);
        Assert.False(initial[0].Complete);
        Assert.False(initial[1].Complete);
        Assert.False(initial[2].Complete);
        Assert.False(initial[3].Complete);

        HostingSetup.Configure(session.Plan.Providers["hosting"]!, "hetzner", "hcloud");
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(accountId);
        session.ApplyCloudflareAccountDefaults(accountId);
        session.Inputs["cloudflare_zone_id"] = JsonSerializer.Serialize(zoneId);
        session.Inputs["target_region"] = JsonSerializer.Serialize("ash");
        session.Inputs["target_size"] = JsonSerializer.Serialize("cpx31");
        session.Inputs["target_image"] = JsonSerializer.Serialize("ubuntu-24.04");

        var ready = GuidedDrTest.EvaluateStages(session, session.Check(_ => true));
        Assert.All(ready, stage => Assert.True(stage.Complete));
    }

    [Fact]
    public async Task InteractiveGuidedDrillWalksThroughFourStagesWithBestFitDefaultsAndPasses()
    {
        var draftRoot = Path.Combine(Path.GetTempPath(), "drtui-guided-" + Guid.NewGuid().ToString("N"));
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);

        var cf = new CloudflareAccounts((arguments, _) =>
        {
            if (arguments is ["auth", "whoami", ..])
                return Task.FromResult(new SetupCommandResult(0, JsonSerializer.Serialize(new
                {
                    authenticated = true,
                    tokenValid = true,
                    accounts = new[] { new { id = accountId, name = "Acme Prod" } }
                })));
            if (arguments is ["zones", "list", ..])
                return Task.FromResult(new SetupCommandResult(0, JsonSerializer.Serialize(new[]
                {
                    new { id = zoneId, name = "acme.example", account = new { id = accountId } }
                })));
            if (arguments is ["dns", "records", "list", ..])
                return Task.FromResult(new SetupCommandResult(0, JsonSerializer.Serialize(new[]
                {
                    new { id = "1".PadLeft(32, '0'), name = "*.acme.example", type = "A" },
                    new { id = "2".PadLeft(32, '0'), name = "app.acme.example", type = "CNAME" }
                })));
            throw new InvalidOperationException("Unexpected cf command: " + string.Join(' ', arguments));
        });

        // Scripted responses:
        // 1.2 Test scope: Enter (Safe dry-run)
        // 1.3 Hosting provider: Enter (Hetzner Cloud)
        // 2.2 Cloudflare account: Enter (Acme Prod)
        // 2.3 DNS zone: Enter (acme.example)
        // 2.4 Discover recovery domains now? Y, Enter -> Discover with cf (Enter) -> Select *.acme.example (Space), Down, Select app.acme.example (Space), Enter
        // 3.x Accept recommended standby host defaults: Enter (Yes)
        // 4.x Run pilot-light dry-run drill now: Enter (Yes)
        var keys = new[]
        {
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Enter,
            ConsoleKey.Y, ConsoleKey.Enter, ConsoleKey.Enter, ConsoleKey.Spacebar, ConsoleKey.DownArrow, ConsoleKey.Spacebar, ConsoleKey.Enter,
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
                cloudflareAccounts: cf,
                toolExists: _ => true);

            Assert.Equal(0, exitCode);
            Assert.Equal(0, input.Remaining);

            var output = writer.ToString();
            Assert.Contains("Stage 1/4: Choose Your Best-Fit Route", output);
            Assert.Contains("Stage 2/4: Connect Cloudflare & Backups", output);
            Assert.Contains("Stage 3/4: Configure Standby Target Sizing", output);
            Assert.Contains("Stage 4/4: Run Pilot-Light DR Test", output);
            Assert.Contains("Phase 1: Secrets & Auth", output);
            Assert.Contains("Phase 4: Apps & Traffic Cutover", output);
            Assert.Contains("DR TEST PASSED", output);
            Assert.Contains("app.acme.example", output);
            Assert.Contains("*.acme.example", output);

            // Confirm draft was saved with Hetzner defaults + Cloudflare IDs + recovery domains
            var savedDraft = Path.Combine(draftRoot, "coolify-s3-cloudflare", "plan.drp.yaml");
            Assert.True(File.Exists(savedDraft));
            var loaded = new Session(PlanLoader.Load(savedDraft));
            Assert.Equal("hetzner", (string?)loaded.Plan.Providers["hosting"]?["config"]?["provider"]);
            Assert.Equal(JsonSerializer.Serialize("ash"), loaded.Inputs["target_region"]);
            Assert.Equal(JsonSerializer.Serialize("cpx31"), loaded.Inputs["target_size"]);
            Assert.Equal(JsonSerializer.Serialize("debian-12"), loaded.Inputs["target_image"]);
            Assert.Equal(JsonSerializer.Serialize(accountId), loaded.Inputs["cloudflare_account_id"]);
            Assert.Equal(JsonSerializer.Serialize(zoneId), loaded.Inputs["cloudflare_zone_id"]);
            Assert.Equal(new[] { "*.acme.example", "app.acme.example" }, WetRunRunner.ConfiguredDomains(loaded));
        }
        finally
        {
            AnsiConsole.Console = previous;
            if (Directory.Exists(draftRoot)) Directory.Delete(draftRoot, true);
        }
    }

    [Fact]
    public void CloudflarePresetAndDebianImagesAreAvailableAcrossProviders()
    {
        var cloudflare = GuidedDrTest.FindPreset("cloudflare");
        Assert.NotNull(cloudflare);
        Assert.Equal("cf", cloudflare.Cli);
        Assert.Contains(cloudflare.Images, image => image.Value.StartsWith("debian:", StringComparison.Ordinal));

        var hetzner = GuidedDrTest.FindPreset("hetzner");
        Assert.NotNull(hetzner);
        Assert.Contains(hetzner.Images, image => image.Value == "debian-12");

        var digitalOcean = GuidedDrTest.FindPreset("digitalocean");
        Assert.NotNull(digitalOcean);
        Assert.Contains(digitalOcean.Images, image => image.Value == "debian-12-x64");
    }
}
