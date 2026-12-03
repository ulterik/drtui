using System.Text.Json;
using Spectre.Console;

namespace Drtui;

internal sealed record PresetOption(string Value, string Label);

internal sealed record HostingPreset(
    string Provider,
    string DisplayName,
    string Cli,
    IReadOnlyList<PresetOption> Regions,
    IReadOnlyList<PresetOption> Sizes,
    IReadOnlyList<PresetOption> Images);

internal sealed record StageSubstep(string Id, string Title, bool Done, string Detail);
internal sealed record TestStage(int Number, string Title, IReadOnlyList<StageSubstep> Substeps)
{
    public bool Complete => Substeps.All(s => s.Done);
}

internal sealed record RecoveryPhaseGroup(string Title, IReadOnlyList<(string Id, string Name, string Uses, string? Transaction)> Steps);

internal static class GuidedDrTest
{
    internal static IReadOnlyList<HostingPreset> Presets { get; } =
    [
        new(
            "hetzner",
            "Hetzner Cloud (fast NVMe VPS)",
            "hcloud",
            [
                new("ash", "ash — Ashburn, US East (recommended)"),
                new("hil", "hil — Hillsboro, US West"),
                new("nbg1", "nbg1 — Nuremberg, EU"),
                new("fsn1", "fsn1 — Falkenstein, EU")
            ],
            [
                new("cpx31", "cpx31 — 4 vCPU, 8 GB RAM, 160 GB NVMe (recommended)"),
                new("cpx41", "cpx41 — 8 vCPU, 16 GB RAM, 240 GB NVMe"),
                new("cpx51", "cpx51 — 16 vCPU, 32 GB RAM, 360 GB NVMe")
            ],
            [
                new("debian-12", "debian-12 — Debian 12 Bookworm (recommended)"),
                new("debian-13", "debian-13 — Debian 13 Trixie"),
                new("ubuntu-24.04", "ubuntu-24.04 — Ubuntu 24.04 LTS"),
                new("ubuntu-22.04", "ubuntu-22.04 — Ubuntu 22.04 LTS")
            ]),
        new(
            "cloudflare",
            "Cloudflare (Containers / Sandbox)",
            "cf",
            [
                new("auto", "auto — Cloudflare global network (recommended)"),
                new("wnam", "wnam — Western North America"),
                new("enam", "enam — Eastern North America"),
                new("weur", "weur — Western Europe"),
                new("apac", "apac — Asia-Pacific")
            ],
            [
                new("standard-1", "standard-1 — 1/2 vCPU, 4 GiB RAM, 8 GB disk (recommended)"),
                new("standard-2", "standard-2 — 1 vCPU, 6 GiB RAM, 12 GB disk"),
                new("standard-3", "standard-3 — 2 vCPU, 8 GiB RAM, 16 GB disk"),
                new("standard-4", "standard-4 — 4 vCPU, 12 GiB RAM, 20 GB disk")
            ],
            [
                new("debian:bookworm-slim", "debian:bookworm-slim — Debian 12 Bookworm (recommended)"),
                new("debian:trixie-slim", "debian:trixie-slim — Debian 13 Trixie"),
                new("ubuntu:24.04", "ubuntu:24.04 — Ubuntu 24.04 LTS")
            ]),
        new(
            "digitalocean",
            "DigitalOcean Droplets",
            "doctl",
            [
                new("nyc3", "nyc3 — New York 3 (recommended)"),
                new("sfo3", "sfo3 — San Francisco 3"),
                new("fra1", "fra1 — Frankfurt 1"),
                new("ams3", "ams3 — Amsterdam 3")
            ],
            [
                new("s-4vcpu-8gb", "s-4vcpu-8gb — 4 vCPU, 8 GB RAM, 160 GB SSD (recommended)"),
                new("s-4vcpu-16gb", "s-4vcpu-16gb — 4 vCPU, 16 GB RAM, 320 GB SSD"),
                new("s-8vcpu-16gb", "s-8vcpu-16gb — 8 vCPU, 16 GB RAM, 320 GB SSD")
            ],
            [
                new("debian-12-x64", "debian-12-x64 — Debian 12 Bookworm (recommended)"),
                new("ubuntu-24-04-x64", "ubuntu-24-04-x64 — Ubuntu 24.04 LTS"),
                new("ubuntu-22-04-x64", "ubuntu-22-04-x64 — Ubuntu 22.04 LTS")
            ])
    ];

    internal static HostingPreset? FindPreset(string? provider) =>
        Presets.FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<TestStage> EvaluateStages(
        Session session,
        IReadOnlyList<Check> checks,
        bool includeSnapshots = false)
    {
        var hostingProvider = HostingSetup.Providers(session.Plan).FirstOrDefault().Value;
        var providerName = (string?)hostingProvider?["config"]?["provider"];
        var hostingOk = checks.Where(c => c.Label.StartsWith("hosting ", StringComparison.Ordinal)).All(c => c.Error is null);
        var hasCompatNote = checks.Any(c => c.Label.StartsWith("target compatibility ", StringComparison.Ordinal) && c.Error is not null);

        var stage1 = new TestStage(1, "Best-Fit Route",
        [
            new("1.1", "Recovery plan", true, (string?)session.Plan.Metadata["name"] ?? "Plan"),
            new("1.2", "Standby hosting provider", hostingOk,
                hostingOk
                    ? hasCompatNote ? $"{providerName} (dry-run ready; live adapter pending)" : (providerName ?? "Configured")
                    : "Select a hosting provider")
        ]);

        var cfToolOk = checks.Where(c => c.Label == "CLI cf").All(c => c.Error is null);
        var accountOk = session.Plan.Inputs["cloudflare_account_id"] is null ||
            checks.FirstOrDefault(c => c.Label == "input cloudflare_account_id")?.Error is null;
        var r2Ok = session.Plan.Inputs["r2_endpoint"] is null ||
            checks.FirstOrDefault(c => c.Label == "input r2_endpoint")?.Error is null;
        var zoneOk = session.Plan.Inputs["cloudflare_zone_id"] is null ||
            checks.FirstOrDefault(c => c.Label == "input cloudflare_zone_id")?.Error is null;
        var vaultOk = checks.Where(c => c.Label.StartsWith("keyvault ", StringComparison.Ordinal)).All(c => c.Error is null);

        var stage2Substeps = new List<StageSubstep>
        {
            new("2.1", "Cloudflare CLI (cf)", cfToolOk, cfToolOk ? "Installed" : "Missing on PATH"),
            new("2.2", "Cloudflare account & R2 endpoint", accountOk && r2Ok && vaultOk,
                accountOk && r2Ok && vaultOk ? "Configured" : "Select account via cf"),
            new("2.3", "DNS zone", zoneOk, zoneOk ? "Configured" : "Select zone via cf")
        };

        var hasDomainsInput = session.Plan.Inputs["recovery_domains"] is not null;
        if (hasDomainsInput)
        {
            var domainsCheck = checks.FirstOrDefault(c => c.Label == "input recovery_domains");
            var domainsOk = domainsCheck?.Error is null;
            var configuredDomains = domainsOk ? WetRunRunner.ConfiguredDomains(session) : [];
            var domainDetail = !domainsOk
                ? domainsCheck!.Error!
                : configuredDomains.Count > 0
                    ? $"{configuredDomains.Count} configured ({FormatDomainPreview(configuredDomains)})"
                    : "None configured (optional; manifest/--host used)";
            stage2Substeps.Add(new("2.4", "Recovery domains", domainsOk, domainDetail));
        }

        var recoveryInputs = session.Plan.Inputs
            .Where(item => Session.InputPhase(item.Value) == "recovery")
            .Select(item => item.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (recoveryInputs.Length > 0)
        {
            var snapshotStepId = hasDomainsInput ? "2.5" : "2.4";
            var configuredCount = recoveryInputs.Count(name => session.Inputs.ContainsKey(name));
            var snapshotDone = !includeSnapshots || configuredCount == recoveryInputs.Length;
            stage2Substeps.Add(new(snapshotStepId, "Backup snapshot & manifest", snapshotDone,
                configuredCount == recoveryInputs.Length
                    ? $"{configuredCount}/{recoveryInputs.Length} pinned"
                    : includeSnapshots
                        ? $"{configuredCount}/{recoveryInputs.Length} set (required for full check)"
                        : $"{configuredCount}/{recoveryInputs.Length} set (optional for dry-run)"));
        }
        var stage2 = new TestStage(2, "Cloudflare & Backups", stage2Substeps);

        var regionOk = session.Plan.Inputs["target_region"] is null ||
            checks.FirstOrDefault(c => c.Label == "input target_region")?.Error is null;
        var sizeOk = session.Plan.Inputs["target_size"] is null ||
            checks.FirstOrDefault(c => c.Label == "input target_size")?.Error is null;
        var imageOk = session.Plan.Inputs["target_image"] is null ||
            checks.FirstOrDefault(c => c.Label == "input target_image")?.Error is null;

        var stage3 = new TestStage(3, "Standby Target Sizing",
        [
            new("3.1", "Region", regionOk, regionOk ? ReadInput(session, "target_region") : "Not set"),
            new("3.2", "Machine size", sizeOk, sizeOk ? ReadInput(session, "target_size") : "Not set"),
            new("3.3", "OS image", imageOk, imageOk ? ReadInput(session, "target_image") : "Not set")
        ]);

        var readyForDryRun = stage1.Complete && stage2.Complete && stage3.Complete;
        var stage4 = new TestStage(4, "DR Test Execution",
        [
            new("4.1", "Validate recovery step DAG", readyForDryRun,
                readyForDryRun ? $"{session.Plan.Steps.Count} step(s) ready" : "Finish stages 1-3 first")
        ]);

        return [stage1, stage2, stage3, stage4];
    }

    internal static IReadOnlyList<RecoveryPhaseGroup> GroupRecoverySteps(Plan plan, string? toStep = null)
    {
        var ordered = PilotLightCli.ResolveExecutionSteps(plan, toStep);
        var stepMap = plan.Steps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);

        if (plan.IsLayered)
        {
            var orderedSet = new HashSet<string>(ordered, StringComparer.Ordinal);
            var groups = new List<RecoveryPhaseGroup>();
            foreach (var layer in plan.Layers)
            {
                var layerSteps = new List<(string Id, string Name, string Uses, string? Transaction)>();
                foreach (var id in ordered)
                {
                    if (!orderedSet.Contains(id)) continue;
                    if (plan.LayerOfStep(id)?.Id != layer.Id) continue;
                    var step = stepMap[id];
                    layerSteps.Add((id, (string?)step["name"] ?? id, (string?)step["uses"] ?? "", (string?)step["transaction"]));
                }
                if (layerSteps.Count > 0)
                    groups.Add(new RecoveryPhaseGroup($"Layer {layer.Order}: {layer.Name}", layerSteps));
            }
            return groups;
        }

        var buckets = new (string Title, List<(string Id, string Name, string Uses, string? Transaction)> Steps)[]
        {
            ("Phase 1: Secrets & Auth", []),
            ("Phase 2: Standby Host", []),
            ("Phase 3: Backup & Restore", []),
            ("Phase 4: Apps & Traffic Cutover", [])
        };

        foreach (var id in ordered)
        {
            var step = stepMap[id];
            var uses = (string?)step["uses"] ?? "";
            var name = (string?)step["name"] ?? id;
            var tx = (string?)step["transaction"];
            var provider = uses.Split('/')[0];

            var index = provider switch
            {
                "recovery_secrets" => 0,
                "hosting" or "engine" => 1,
                "s3" or "github" or "coolify" => 2,
                "compose" when id.Contains("database", StringComparison.OrdinalIgnoreCase) ||
                               id.Contains("runtime", StringComparison.OrdinalIgnoreCase) => 2,
                _ => 3
            };
            buckets[index].Steps.Add((id, name, uses, tx));
        }

        return buckets
            .Where(bucket => bucket.Steps.Count > 0)
            .Select(bucket => new RecoveryPhaseGroup(bucket.Title, bucket.Steps))
            .ToArray();
    }

    internal static async Task<int> RunAsync(
        DrEnvironment environment,
        string? planPath = null,
        string? draftRoot = null,
        CloudflareAccounts? cloudflareAccounts = null,
        Func<string, bool>? toolExists = null,
        Func<string, Task>? login = null,
        string? hostsFilePath = null,
        string? wetRunStateRoot = null,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand = null)
    {
        if (!AnsiConsole.Profile.Capabilities.Interactive)
            throw new InvalidDataException("Interactive DR test requires a terminal. Use 'drtui test --dry-run' or 'drtui status' in non-interactive shells.");

        RenderBanner(environment);

        // Stage 1: Best-Fit Route
        RenderStageHeader(1, 4, "Choose Your Best-Fit Route");
        var sourcePath = planPath ?? SelectBestFitPlan();
        if (sourcePath is null) return 0;

        var basePlan = PlanLoader.Load(sourcePath);
        var session = new Session(basePlan);
        var draftPath = PlanStorage.DraftPath(session, draftRoot);
        if (File.Exists(draftPath))
        {
            var saved = PlanLoader.Load(draftPath);
            if ((string?)saved.Metadata["id"] == (string?)basePlan.Metadata["id"])
            {
                PilotLightCli.SyncInputPhases(basePlan, saved);
                if (AnsiConsole.Confirm("Resume your saved pilot-light configuration?", true))
                    session = new Session(saved);
            }
        }

        // If a previous wet run is still active for this plan, offer immediate teardown first
        var effectiveWetRunStateRoot = wetRunStateRoot ?? (draftRoot is not null ? Path.Combine(draftRoot, "wet-runs") : null);
        var planId = (string?)session.Plan.Metadata["id"] ?? "";
        var activeWetRun = !string.IsNullOrWhiteSpace(planId) ? WetRunState.Load(planId, effectiveWetRunStateRoot) : null;
        if (activeWetRun is not null)
        {
            RenderActiveWetRunPanel(activeWetRun);
            if (AnsiConsole.Confirm("Tear down this active wet-run instance and revert local hosts file now?", true))
            {
                return await RunInteractiveTeardownAsync(activeWetRun, effectiveWetRunStateRoot, runCommand);
            }
        }

        var testScope = SelectTestScope(session.Plan);
        var isWetRun = testScope == "wet-run";
        var includeSnapshots = testScope is "full" or "wet-run";
        var toStep = testScope == "prefix" ? SelectMilestoneStep(session.Plan) : null;

        if (HostingSetup.Providers(session.Plan).Any())
            ConfigureBestFitHosting(session, isWetRun);

        SaveQuietly(session, draftRoot);

        // Stage 2: Cloudflare & Backups
        RenderStageHeader(2, 4, "Connect Cloudflare & Backups");
        await ConfigureCloudflareStageAsync(session, environment, includeSnapshots, cloudflareAccounts, toolExists, login);
        SaveQuietly(session, draftRoot);

        // Stage 3: Standby Target Sizing
        if (HasTargetSizingInputs(session.Plan))
        {
            RenderStageHeader(3, 4, "Configure Standby Target Sizing");
            ConfigureTargetSizingStage(session);
            SaveQuietly(session, draftRoot);
        }

        // Stage 4: Run DR Test
        RenderStageHeader(4, 4, isWetRun ? "Run Pilot-Light Wet Run" : "Run Pilot-Light DR Test");
        var checks = session.Check(toolExists);
        var stages = EvaluateStages(session, checks, includeSnapshots);
        RenderStageChecklist(stages);

        var ready = stages[0].Complete && stages[1].Complete && stages[2].Complete;
        if (!ready)
        {
            AnsiConsole.MarkupLine("[yellow]Some required items are still incomplete.[/] Run [aqua]drtui drill[/] again or [aqua]drtui status[/] to review.");
            return 1;
        }

        if (isWetRun)
        {
            return await RunInteractiveWetRunAsync(session, draftPath, hostsFilePath, effectiveWetRunStateRoot, toolExists, runCommand);
        }

        if (!AnsiConsole.Confirm("Run the pilot-light dry-run drill now? (No servers or DNS will be changed)", true))
        {
            AnsiConsole.MarkupLine($"[grey]Configuration saved to {Markup.Escape(draftPath)}. Run [aqua]drtui test --dry-run[/] anytime.[/]");
            return 0;
        }

        var phases = GroupRecoverySteps(session.Plan, toStep);
        var totalSteps = 0;
        foreach (var phase in phases)
        {
            AnsiConsole.MarkupLine($"\n[bold aqua]{Markup.Escape(phase.Title)}[/]");
            foreach (var step in phase.Steps)
            {
                totalSteps++;
                var tx = step.Transaction is not null ? $" [grey][[tx:{Markup.Escape(step.Transaction)}]][/]" : "";
                AnsiConsole.MarkupLine($"  [green]✓[/] {Markup.Escape(step.Name)} [grey]({Markup.Escape(step.Uses)})[/]{tx}");
            }
        }

        var r2Preflight = await WetRunRunner.VerifyR2PreflightAsync(session, cloudflareAccounts, runCommand);
        if (r2Preflight.Checked)
        {
            if (!r2Preflight.Ok)
            {
                AnsiConsole.MarkupLine($"\n[red]✗ R2 backup & object discovery failed:[/] {Markup.Escape(r2Preflight.Error ?? r2Preflight.Detail)}");
                AnsiConsole.Write(new Panel(
                    $"[red bold]DR TEST FAILED[/] — R2 object discovery check failed during dry-run.\n" +
                    $"[grey]Error:[/] {Markup.Escape(r2Preflight.Error ?? r2Preflight.Detail)}\n" +
                    $"[grey]Saved config:[/] {Markup.Escape(draftPath)}")
                    .Border(BoxBorder.Rounded)
                    .BorderColor(Color.Red));
                return 1;
            }
            AnsiConsole.MarkupLine($"\n[bold aqua]Storage Preflight[/]");
            AnsiConsole.MarkupLine($"  [green]✓[/] R2 backup & object discovery [grey]({Markup.Escape(r2Preflight.Detail)})[/]");
        }

        var concreteDomains = WetRunRunner.ConfiguredHostnames(session);
        var wildcardDomains = WetRunRunner.ConfiguredWildcardDomains(session);
        var summaryLines = new List<string>
        {
            $"[green bold]DR TEST PASSED[/] — validated {totalSteps} step(s) across {phases.Count} phase(s) in dry-run."
        };
        if (r2Preflight.Checked)
            summaryLines.Add($"[grey]R2 storage:[/] [green]{Markup.Escape(r2Preflight.Detail)}[/]");
        if (concreteDomains.Count > 0)
            summaryLines.Add($"[grey]Recovery domains (hosts file):[/] [white]{Markup.Escape(string.Join(", ", concreteDomains))}[/]");
        if (wildcardDomains.Count > 0)
            summaryLines.Add($"[grey]Wildcard domains:[/] [yellow]{Markup.Escape(string.Join(", ", wildcardDomains))}[/] [grey](OS hosts files do not support '*'; map concrete subdomains via manifest or --host during wet run)[/]");
        if (concreteDomains.Count == 0 && wildcardDomains.Count == 0)
            summaryLines.Add("[grey]Recovery domains:[/] none configured (manifest routes or --host will be used during wet run)");
        summaryLines.Add($"[grey]Saved config:[/] {Markup.Escape(draftPath)}");
        summaryLines.Add("[grey]Next:[/] [aqua]drtui status[/] | [aqua]drtui test --dry-run[/] | [aqua]drtui test --wet-run[/]");

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Panel(string.Join("\n", summaryLines))
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Green));

        return 0;
    }

    private static void RenderBanner(DrEnvironment environment)
    {
        AnsiConsole.Clear();
        AnsiConsole.Write(new Rule($"[bold aqua]DRTUI[/] {environment.PromptMarkup} [grey]Interactive Pilot-Light DR Test[/]")
            .LeftJustified().RuleStyle("teal"));
        AnsiConsole.MarkupLine("[grey]4 stages: [white]1. Best-Fit Route[/] → [white]2. Cloudflare & Backups[/] → [white]3. Standby Target[/] → [white]4. DR Test[/][/]");
        AnsiConsole.WriteLine();
    }

    private static void RenderStageHeader(int stage, int total, string title)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule($"[bold aqua]Stage {stage}/{total}: {Markup.Escape(title)}[/]")
            .LeftJustified().RuleStyle("aqua"));
    }

    internal static void RenderStageChecklist(IReadOnlyList<TestStage> stages)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Teal)
            .AddColumn("[bold aqua]Step[/]")
            .AddColumn("[bold aqua]Status[/]")
            .AddColumn("[bold aqua]Detail[/]");

        foreach (var stage in stages)
        {
            var badge = stage.Complete ? "[green]READY[/]" : "[yellow]PENDING[/]";
            table.AddRow($"[bold]{stage.Number}. {Markup.Escape(stage.Title)}[/]", badge, "");
            foreach (var sub in stage.Substeps)
            {
                var subBadge = sub.Done ? "[green]OK[/]" : "[yellow]TODO[/]";
                table.AddRow($"  {Markup.Escape(sub.Id)} {Markup.Escape(sub.Title)}", subBadge, Markup.Escape(sub.Detail));
            }
        }
        AnsiConsole.Write(table);
    }

    private static string? SelectBestFitPlan()
    {
        var discovered = PlanLoader.Discover("examples");
        if (discovered.Length == 0)
            throw new InvalidDataException("No recovery plans found in examples/.");

        const string exitChoice = "Exit";
        var previews = discovered.Select(PlanPreview.Load).ToArray();
        var options = previews.Select(p => $"{p.Name} ({p.Path})").Concat([exitChoice]).ToArray();
        var chosen = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("[aqua]1.1[/] Which workload are you protecting?")
            .UseConverter(Markup.Escape)
            .AddChoices(options));

        if (chosen == exitChoice) return null;
        return previews.Single(p => $"{p.Name} ({p.Path})" == chosen).Path;
    }

    private static string SelectTestScope(Plan plan)
    {
        const string safeDryRun = "Safe dry-run (recommended — validates config & full recovery graph, no snapshot hashes needed)";
        const string prefixDryRun = "Milestone dry-run (stop at a specific recovery step, e.g. verify_target)";
        const string fullCheck = "Full failover readiness check (includes selecting R2 backup & manifest objects)";
        const string wetRun = "Wet run (start backup instance, restore data, set local hosts file for testing, then optional teardown)";

        var choice = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("[aqua]1.2[/] How thorough should this DR test be?")
            .AddChoices(safeDryRun, prefixDryRun, fullCheck, wetRun));

        return choice == wetRun ? "wet-run"
            : choice == fullCheck ? "full"
            : choice == prefixDryRun ? "prefix"
            : "dry-run";
    }

    private static string SelectMilestoneStep(Plan plan)
    {
        var ordered = PlanLoader.ValidateDependencies(plan.Steps);
        var stepMap = plan.Steps.ToDictionary(s => (string)s!["id"]!, s => (string?)s!["name"] ?? (string)s!["id"]!, StringComparer.Ordinal);
        var choices = ordered.Select(id => $"{id} — {stepMap[id]}").ToArray();
        var chosen = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Stop dry-run after which milestone?")
            .PageSize(12)
            .UseConverter(Markup.Escape)
            .AddChoices(choices));
        return chosen.Split(" — ")[0];
    }

    private static void ConfigureBestFitHosting(Session session, bool isWetRun = false)
    {
        var hostingEntry = HostingSetup.Providers(session.Plan).First();
        var currentProvider = (string?)hostingEntry.Value?["config"]?["provider"];

        if (!string.IsNullOrWhiteSpace(currentProvider))
        {
            var compatIssue = HostingSetup.CompatibilityIssue(session.Plan, hostingEntry.Value!);
            if (isWetRun && compatIssue is not null)
            {
                AnsiConsole.MarkupLine($"[yellow]Note:[/] {Markup.Escape(compatIssue)}");
                AnsiConsole.MarkupLine("[yellow]Choose a Linux VPS provider (Hetzner or DigitalOcean) for a live wet run.[/]");
            }
            else if (AnsiConsole.Confirm($"[aqua]1.3[/] Keep standby host provider [green]{Markup.Escape(currentProvider)}[/]?", true))
                return;
        }

        const string custom = "Other provider (enter custom CLI)";
        var choices = Presets.Select(p => p.DisplayName).Concat([custom]).ToArray();
        var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("[aqua]1.3[/] Choose your standby host provider:")
            .UseConverter(Markup.Escape)
            .AddChoices(choices));

        var preset = Presets.FirstOrDefault(p => p.DisplayName == selected);
        var provider = preset?.Provider ?? AnsiConsole.Ask<string>("Provider identifier (lowercase, e.g. linode):");
        var cli = preset?.Cli ?? AnsiConsole.Ask<string>("Provider CLI executable (e.g. linode-cli):");
        HostingSetup.Configure(hostingEntry.Value!, provider, cli);
        AnsiConsole.MarkupLine($"[green]✓[/] Standby host set to [bold]{Markup.Escape(provider)}[/] (CLI: [aqua]{Markup.Escape(cli)}[/]).");
    }

    private static async Task<int> RunInteractiveWetRunAsync(
        Session session,
        string draftPath,
        string? hostsFilePath,
        string? wetRunStateRoot,
        Func<string, bool>? toolExists,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        var (wetSteps, skippedCutover) = WetRunRunner.PartitionSteps(session.Plan);
        AnsiConsole.MarkupLine($"\n[bold aqua]Wet Run Plan:[/] {wetSteps.Length} recovery step(s) will execute; " +
            $"{skippedCutover.Length} public DNS/tunnel cutover step(s) will be [yellow]skipped[/].");
        AnsiConsole.MarkupLine("[grey]Your local hosts file will be updated to point to the standby instance so you can test it safely.[/]");

        if (!AnsiConsole.Confirm("Start the wet run now? (Provisions a real standby instance and restores data; production DNS will NOT change)", true))
        {
            AnsiConsole.MarkupLine($"[grey]Configuration saved to {Markup.Escape(draftPath)}. Run [aqua]drtui test --wet-run[/] anytime.[/]");
            return 0;
        }

        var result = await WetRunRunner.ExecuteAsync(
            session,
            new WetRunOptions(
                HostsFilePath: hostsFilePath,
                StateRoot: wetRunStateRoot,
                RunCommand: runCommand,
                ToolExists: toolExists),
            onStepCompleted: step =>
            {
                var badge = step.Success ? "[green]✓[/]" : "[red]✗[/]";
                AnsiConsole.MarkupLine($"  {badge} {Markup.Escape(step.Name)} [grey]({Markup.Escape(step.Uses)})[/] — {Markup.Escape(step.Detail)}");
            });

        if (!result.Success)
        {
            AnsiConsole.MarkupLine($"\n[red bold]WET RUN FAILED:[/] {Markup.Escape(result.Error ?? "Unknown error")}");
            if (result.Record is not null)
            {
                AnsiConsole.MarkupLine($"[yellow]Standby instance '{Markup.Escape(result.Record.InstanceName)}' ({Markup.Escape(result.Record.InstanceIp)}) was already provisioned.[/]");
                if (AnsiConsole.Confirm("Tear down the partially provisioned standby instance now?", true))
                {
                    await RunInteractiveTeardownAsync(result.Record, wetRunStateRoot, runCommand);
                }
                else
                {
                    AnsiConsole.MarkupLine("[grey]Run [aqua]drtui test --teardown[/] later to remove the instance.[/]");
                }
            }
            return 1;
        }

        var record = result.Record;
        var hostsUpdate = result.HostsUpdate;
        var wildcards = result.WildcardDomains ?? [];

        // If no concrete hostnames were mapped (or only wildcard domains were saved), ask for concrete hostname(s)
        if (record is not null && record.Hostnames.Count == 0)
        {
            if (wildcards.Count > 0)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Note:[/] Wildcard domain(s) ([white]{Markup.Escape(string.Join(", ", wildcards))}[/]) cannot be written directly to the OS hosts file.");
            }
            var entered = AnsiConsole.Ask<string>(
                $"Enter comma-separated concrete hostname(s) to map to [green]{Markup.Escape(record.InstanceIp)}[/] in your local hosts file:");
            var hostnames = entered.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (hostnames.Length > 0)
            {
                (record, hostsUpdate) = WetRunRunner.ApplyHosts(record, hostnames, wetRunStateRoot);
            }
        }

        if (record is not null)
        {
            RenderWetRunReadyPanel(record, hostsUpdate, wildcards);

            // Pause so the user can test the spun-up remote instance locally before deciding on teardown
            AnsiConsole.Confirm("Have you finished testing the remote standby instance?", true);

            if (AnsiConsole.Confirm("Tear down the standby instance and revert your local hosts file now?", true))
            {
                return await RunInteractiveTeardownAsync(record, wetRunStateRoot, runCommand);
            }

            AnsiConsole.MarkupLine(
                $"[yellow]Standby instance '{Markup.Escape(record.InstanceName)}' ({Markup.Escape(record.InstanceIp)}) left running.[/]\n" +
                "[grey]Run [aqua]drtui test --teardown[/] or [aqua]drtui teardown[/] anytime to destroy the instance and revert your hosts file.[/]");
        }

        return 0;
    }

    private static async Task<int> RunInteractiveTeardownAsync(
        WetRunRecord record,
        string? wetRunStateRoot,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        AnsiConsole.MarkupLine($"\n[bold aqua]Tearing down wet-run instance '{Markup.Escape(record.InstanceName)}' ({Markup.Escape(record.InstanceIp)})...[/]");
        var teardown = await WetRunRunner.TeardownAsync(
            record,
            new WetRunTeardownOptions(StateRoot: wetRunStateRoot, RunCommand: runCommand));

        foreach (var entry in teardown.Log)
            AnsiConsole.MarkupLine($"  [grey]•[/] {Markup.Escape(entry)}");

        if (teardown.Success)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Panel(
                $"[green bold]WET RUN TEARDOWN COMPLETE[/]\n" +
                $"[grey]Instance destroyed:[/] {Markup.Escape(record.InstanceName)} ({Markup.Escape(record.InstanceId)})\n" +
                $"[grey]Hosts file reverted:[/] {Markup.Escape(teardown.HostsRevert.Path)}")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Green));
            return 0;
        }

        AnsiConsole.MarkupLine($"[red]Teardown completed with errors:[/] {Markup.Escape(teardown.Error ?? "Unknown error")}");
        return 1;
    }

    private static void RenderActiveWetRunPanel(WetRunRecord record)
    {
        var mappings = record.Hostnames.Count > 0
            ? string.Join(", ", record.Hostnames.Select(h => $"{h} → {record.InstanceIp}"))
            : "(no hosts entries)";
        AnsiConsole.Write(new Panel(
            $"[yellow bold]ACTIVE WET RUN DETECTED[/]\n" +
            $"[grey]Plan:[/]     {Markup.Escape(record.PlanName)} ({Markup.Escape(record.PlanId)})\n" +
            $"[grey]Instance:[/] {Markup.Escape(record.InstanceName)} ({Markup.Escape(record.Provider)}, id: {Markup.Escape(record.InstanceId)})\n" +
            $"[grey]IP:[/]       {Markup.Escape(record.InstanceIp)}\n" +
            $"[grey]Hosts:[/]    {Markup.Escape(mappings)}")
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Yellow));
    }

    private static void RenderWetRunReadyPanel(
        WetRunRecord record,
        HostsUpdateResult? hostsUpdate,
        IReadOnlyList<string>? wildcardDomains = null)
    {
        var lines = new List<string>
        {
            "[green bold]WET RUN READY FOR TESTING[/]",
            $"[grey]Provider / Instance:[/] {Markup.Escape(record.Provider)} / {Markup.Escape(record.InstanceName)} (id: {Markup.Escape(record.InstanceId)})",
            $"[grey]Standby IP:[/]          [bold white]{Markup.Escape(record.InstanceIp)}[/]",
            $"[grey]Hosts file:[/]          {Markup.Escape(record.HostsFilePath)}"
        };

        if (hostsUpdate is { Applied: true })
        {
            lines.Add("[green]Local hosts file updated:[/]");
            foreach (var host in hostsUpdate.Hostnames)
                lines.Add($"  [aqua]{Markup.Escape(hostsUpdate.IpAddress)}[/]  [white]{Markup.Escape(host)}[/]");
        }
        else if (hostsUpdate is { Applied: false, Error: not null })
        {
            lines.Add($"[yellow]Hosts file could not be updated automatically:[/] {Markup.Escape(hostsUpdate.Error)}");
            lines.Add("[grey]Add these lines manually to test locally:[/]");
            foreach (var host in hostsUpdate.Hostnames)
                lines.Add($"  [aqua]{Markup.Escape(hostsUpdate.IpAddress)}[/]  [white]{Markup.Escape(host)}[/]");
        }

        if (wildcardDomains is { Count: > 0 })
        {
            lines.Add($"[yellow]Wildcard domains (not written to hosts file):[/] {Markup.Escape(string.Join(", ", wildcardDomains))}");
            lines.Add("[grey]OS hosts files do not support '*'. Add concrete subdomains via the recovery manifest or --host.[/]");
        }

        lines.Add("[grey]Production DNS was NOT modified. Test your recovered services now before confirming.[/]");

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Panel(string.Join("\n", lines))
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Aqua));
    }

    private static async Task ConfigureCloudflareStageAsync(
        Session session,
        DrEnvironment environment,
        bool includeSnapshots,
        CloudflareAccounts? accounts,
        Func<string, bool>? toolExists,
        Func<string, Task>? login)
    {
        var checkTool = toolExists ?? Session.ToolExists;
        var checks = session.Check(checkTool);
        var setup = PlanSetup.From(session, checks);

        if (checks.Any(c => c.Label == "CLI cf" && c.Error is not null))
        {
            AnsiConsole.MarkupLine("[yellow]2.1[/] Cloudflare CLI ([aqua]cf[/]) is not on PATH.");
            if (AnsiConsole.Confirm("Open the guided installer for cf?", true))
                await CliInstaller.OpenAsync(checks.Where(c => c.Label == "CLI cf").ToArray(), requiredOnly: true);
        }
        else
        {
            AnsiConsole.MarkupLine("[green]✓[/] [aqua]2.1[/] Cloudflare CLI (cf) found.");
        }

        var accountField = setup.Inputs.FirstOrDefault(f => f.Label == "cloudflare_account_id");
        if (accountField is not null)
        {
            var hasValidAccount = accountField.Error is null;
            if (!hasValidAccount || !AnsiConsole.Confirm($"[aqua]2.2[/] Keep Cloudflare account [green]{Markup.Escape(accountField.DisplayValue)}[/]?", true))
            {
                await PlanSetupWizard.ConfigureCloudflareFieldAsync(session, accountField, environment, accounts, checkTool, login);
            }
            else
            {
                session.ApplyCloudflareAccountDefaults(accountField.DisplayValue);
                AnsiConsole.MarkupLine($"[green]✓[/] [aqua]2.2[/] Cloudflare account & R2 endpoint ready.");
            }
        }

        // Re-evaluate after account selection so zone discovery has the account ID
        checks = session.Check(checkTool);
        setup = PlanSetup.From(session, checks);

        var zoneField = setup.Inputs.FirstOrDefault(f => f.Label == "cloudflare_zone_id");
        if (zoneField is not null)
        {
            var hasValidZone = zoneField.Error is null;
            if (!hasValidZone || !AnsiConsole.Confirm($"[aqua]2.3[/] Keep DNS zone [green]{Markup.Escape(zoneField.DisplayValue)}[/]?", true))
            {
                await PlanSetupWizard.ConfigureCloudflareFieldAsync(session, zoneField, environment, accounts, checkTool, login);
            }
            else
            {
                AnsiConsole.MarkupLine($"[green]✓[/] [aqua]2.3[/] DNS zone ready.");
            }
        }

        checks = session.Check(checkTool);
        setup = PlanSetup.From(session, checks);

        var domainsField = setup.Inputs.FirstOrDefault(f => f.Label == "recovery_domains");
        var snapshotStepId = domainsField is not null ? "2.5" : "2.4";
        if (domainsField is not null)
        {
            var configuredDomains = domainsField.Error is null ? WetRunRunner.ConfiguredDomains(session) : [];
            if (configuredDomains.Count > 0)
            {
                if (!AnsiConsole.Confirm($"[aqua]2.4[/] Keep recovery domains ([green]{Markup.Escape(FormatDomainPreview(configuredDomains))}[/])?", true))
                {
                    await PlanSetupWizard.ConfigureCloudflareFieldAsync(session, domainsField, environment, accounts, checkTool, login);
                }
                else
                {
                    AnsiConsole.MarkupLine("[green]✓[/] [aqua]2.4[/] Recovery domains ready.");
                }
            }
            else if (AnsiConsole.Confirm("[aqua]2.4[/] Discover recovery domains from Cloudflare DNS now?", false))
            {
                await PlanSetupWizard.ConfigureCloudflareFieldAsync(session, domainsField, environment, accounts, checkTool, login);
            }
            else
            {
                AnsiConsole.MarkupLine("[grey]  2.4 Recovery domains skipped (manifest routes or --host will be used during wet runs).[/]");
            }
        }

        if (includeSnapshots)
        {
            checks = session.Check(checkTool);
            setup = PlanSetup.From(session, checks);
            foreach (var name in new[] { "coolify_state_uri", "recovery_manifest_uri" })
            {
                var field = setup.Inputs.FirstOrDefault(f => f.Label == name);
                if (field is null) continue;
                if (field.Error is null && AnsiConsole.Confirm($"[aqua]{snapshotStepId}[/] Keep {name} ({Markup.Escape(field.DisplayValue)})?", true))
                    continue;
                await PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, environment, accounts, checkTool, login);
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"[grey]  {snapshotStepId} Snapshot URIs & SHA-256 hashes skipped for dry-run (resolved at failover time).[/]");
        }
    }

    private static bool HasTargetSizingInputs(Plan plan) =>
        plan.Inputs["target_region"] is not null ||
        plan.Inputs["target_size"] is not null ||
        plan.Inputs["target_image"] is not null;

    private static void ConfigureTargetSizingStage(Session session)
    {
        var provider = (string?)HostingSetup.Providers(session.Plan).FirstOrDefault().Value?["config"]?["provider"];
        var preset = FindPreset(provider);

        var currentRegion = ReadInput(session, "target_region");
        var currentSize = ReadInput(session, "target_size");
        var currentImage = ReadInput(session, "target_image");

        if (preset is not null && string.IsNullOrEmpty(currentRegion) && string.IsNullOrEmpty(currentSize) && string.IsNullOrEmpty(currentImage))
        {
            var bestRegion = preset.Regions[0];
            var bestSize = preset.Sizes[0];
            var bestImage = preset.Images[0];
            AnsiConsole.MarkupLine($"[grey]Recommended best-fit defaults for {Markup.Escape(preset.Provider)}:[/] " +
                $"[white]{Markup.Escape(bestRegion.Value)}[/] / [white]{Markup.Escape(bestSize.Value)}[/] / [white]{Markup.Escape(bestImage.Value)}[/]");
            if (AnsiConsole.Confirm("Accept these recommended standby host defaults?", true))
            {
                session.Inputs["target_region"] = JsonSerializer.Serialize(bestRegion.Value);
                session.Inputs["target_size"] = JsonSerializer.Serialize(bestSize.Value);
                session.Inputs["target_image"] = JsonSerializer.Serialize(bestImage.Value);
                AnsiConsole.MarkupLine("[green]✓[/] Standby target defaults applied.");
                return;
            }
        }

        ConfigureSizingField(session, "3.1", "target_region", "Standby host region", preset?.Regions);
        ConfigureSizingField(session, "3.2", "target_size", "Standby host size", preset?.Sizes);
        ConfigureSizingField(session, "3.3", "target_image", "Standby OS image", preset?.Images);
    }

    private static void ConfigureSizingField(
        Session session, string stepId, string inputName, string title, IReadOnlyList<PresetOption>? options)
    {
        if (session.Plan.Inputs[inputName] is null) return;
        var current = ReadInput(session, inputName);
        if (!string.IsNullOrEmpty(current) &&
            AnsiConsole.Confirm($"[aqua]{stepId}[/] Keep {title.ToLowerInvariant()} [green]{Markup.Escape(current)}[/]?", true))
            return;

        if (options is { Count: > 0 })
        {
            const string customChoice = "Enter custom value";
            var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title($"[aqua]{stepId}[/] {title}:")
                .UseConverter(Markup.Escape)
                .AddChoices(options.Select(o => o.Label).Concat([customChoice])));

            var value = selected == customChoice
                ? AnsiConsole.Ask<string>($"{title}:")
                : options.Single(o => o.Label == selected).Value;
            session.Inputs[inputName] = JsonSerializer.Serialize(value.Trim());
        }
        else
        {
            var value = AnsiConsole.Ask<string>($"[aqua]{stepId}[/] {title}:");
            session.Inputs[inputName] = JsonSerializer.Serialize(value.Trim());
        }
        AnsiConsole.MarkupLine($"[green]✓[/] {title} set to [bold]{Markup.Escape(ReadInput(session, inputName))}[/].");
    }

    private static string FormatDomainPreview(IReadOnlyList<string> domains) =>
        domains.Count <= 3
            ? string.Join(", ", domains)
            : $"{string.Join(", ", domains.Take(3))}, +{domains.Count - 3} more";

    private static string ReadInput(Session session, string name)
    {
        if (!session.Inputs.TryGetValue(name, out var raw)) return "";
        try { return JsonDocument.Parse(raw).RootElement.GetString() ?? raw; }
        catch (JsonException) { return raw; }
    }

    private static void SaveQuietly(Session session, string? draftRoot)
    {
        try { PlanStorage.SaveDraft(session, draftRoot); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { }
    }
}
