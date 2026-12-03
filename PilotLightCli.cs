using System.Text.Json;
using System.Text.Json.Nodes;
using Spectre.Console;

namespace Drtui;

internal sealed record CliResult(string Output, int ExitCode = 0);

internal static class PilotLightCli
{
    internal const string DefaultPlanPath = "examples/coolify-s3-cloudflare/plan.drp.yaml";

    internal static async Task<CliResult> RunAsync(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists = null,
        Func<string, string?>? readEnvironment = null,
        string? defaultPlanPath = null,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand = null)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            return new CliResult(HelpText(), 0);

        var verb = args[0].ToLowerInvariant();
        var rest = args[1..];

        return verb switch
        {
            "init" => await RunInitAsync(rest, environment, toolExists, readEnvironment, defaultPlanPath),
            "status" => RunStatus(rest, environment, toolExists, readEnvironment, defaultPlanPath),
            "backup" => RunBackup(rest, environment, toolExists, readEnvironment, defaultPlanPath),
            "test" => await RunTestAsync(rest, environment, toolExists, readEnvironment, defaultPlanPath, runCommand),
            "wet-run" => await RunWetRunAsync(rest, environment, toolExists, readEnvironment, defaultPlanPath, runCommand),
            "teardown" => await RunTeardownAsync(rest, defaultPlanPath, runCommand),
            "failover" => RunFailover(rest, environment, toolExists, readEnvironment, defaultPlanPath),
            "rollback" => RunRollback(rest, environment, defaultPlanPath),
            _ => new CliResult($"Unknown command '{args[0]}'. Run 'drtui --help' for usage.", 1)
        };
    }

    internal static string HelpText() => """
        drtui — Pilot-light disaster recovery CLI

        Usage:
          drtui                             Start interactive 4-stage DR test & setup
          drtui drill [plan]                Same as above: guided stage-by-stage DR drill
          drtui init [plan] [options]       Configure pilot-light settings (interactive or flags)
          drtui status [plan] [options]     Check readiness of pilot-light config, tools, and auth
          drtui backup [plan] [options]     Preview (--dry-run) layered backup steps (v1alpha2 plans)
          drtui test [plan] [options]       Interactive DR test, --dry-run, --wet-run, or --teardown
          drtui wet-run [plan] [options]    Start backup instance, restore data, update local hosts file
          drtui teardown [plan] [options]   Destroy active wet-run instance and revert local hosts file
          drtui failover [plan] [options]   Preview (--dry-run) or execute pilot-light failover
          drtui rollback [plan] [options]   Preview (--dry-run) or execute rollback steps
          drtui ui [plan-or-dir]            Open legacy interactive table dashboard

        Common options:
          --account <id>          Cloudflare account ID (derives R2 endpoint & Secrets Store default)
          --secrets-account <id>  Override Secrets Store Cloudflare account ID
          --zone <id>             Cloudflare DNS zone ID
          --hosting <provider>    Standby host provider (e.g. cloudflare, hetzner, digitalocean, or name:cli)
          --region <value>        Standby host region
          --size <value>          Standby host size
          --image <value>         Standby host immutable image ID
          --set <key=value>       Set any plan input (repeatable)
          --to <step-id>          Stop test/failover after the given step and its dependencies
          --dry-run               Validate and simulate without mutating infrastructure
          --wet-run               Spin up standby instance, restore data, and map local hosts file
          --teardown              Destroy an active wet-run instance and revert local hosts file
          --host <hostname>       Hostname to map to the wet-run instance in local hosts file (repeatable)
          --hosts-file <path>     Override local hosts file path (defaults to OS hosts file)
          --force                 Required for live failover/rollback in DR_ENV=REMOTE
          --json                  Emit machine-readable JSON output
          --verbose               Include extra diagnostic detail
        """;

    private sealed class ParsedArgs
    {
        public string? PlanPath { get; set; }
        public string? Account { get; set; }
        public string? SecretsAccount { get; set; }
        public string? Zone { get; set; }
        public string? R2Endpoint { get; set; }
        public string? Hosting { get; set; }
        public string? Region { get; set; }
        public string? Size { get; set; }
        public string? Image { get; set; }
        public string? ToStep { get; set; }
        public string? DraftRoot { get; set; }
        public string? HostsFile { get; set; }
        public string? StateRoot { get; set; }
        public bool DryRun { get; set; }
        public bool WetRun { get; set; }
        public bool Teardown { get; set; }
        public bool Force { get; set; }
        public bool Json { get; set; }
        public bool Verbose { get; set; }
        public List<string> Hosts { get; } = [];
        public Dictionary<string, string> Sets { get; } = new(StringComparer.Ordinal);

        public bool HasConfigFlags =>
            Account is not null || SecretsAccount is not null || Zone is not null ||
            R2Endpoint is not null || Hosting is not null || Region is not null ||
            Size is not null || Image is not null || Sets.Count > 0;
    }

    private static ParsedArgs Parse(string[] args)
    {
        var parsed = new ParsedArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string NextValue(string flag) => i + 1 < args.Length
                ? args[++i]
                : throw new InvalidDataException($"Missing value for {flag}.");

            switch (arg)
            {
                case "--account": parsed.Account = NextValue(arg); break;
                case "--secrets-account": parsed.SecretsAccount = NextValue(arg); break;
                case "--zone": parsed.Zone = NextValue(arg); break;
                case "--r2-endpoint": parsed.R2Endpoint = NextValue(arg); break;
                case "--hosting": parsed.Hosting = NextValue(arg); break;
                case "--region": parsed.Region = NextValue(arg); break;
                case "--size": parsed.Size = NextValue(arg); break;
                case "--image": parsed.Image = NextValue(arg); break;
                case "--to": parsed.ToStep = NextValue(arg); break;
                case "--draft-root": parsed.DraftRoot = NextValue(arg); break;
                case "--hosts-file": parsed.HostsFile = NextValue(arg); break;
                case "--state-root": parsed.StateRoot = NextValue(arg); break;
                case "--host": parsed.Hosts.Add(NextValue(arg)); break;
                case "--dry-run": parsed.DryRun = true; break;
                case "--wet-run": parsed.WetRun = true; break;
                case "--teardown": parsed.Teardown = true; break;
                case "--force": parsed.Force = true; break;
                case "--json": parsed.Json = true; break;
                case "--verbose": parsed.Verbose = true; break;
                case "--set":
                    var pair = NextValue(arg);
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) throw new InvalidDataException($"Invalid --set '{pair}'. Use key=value.");
                    parsed.Sets[pair[..eq]] = pair[(eq + 1)..];
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                        throw new InvalidDataException($"Unknown option '{arg}'.");
                    if (parsed.PlanPath is not null)
                        throw new InvalidDataException($"Unexpected argument '{arg}'.");
                    parsed.PlanPath = arg;
                    break;
            }
        }
        return parsed;
    }

    private static (Session Session, string SourcePath, string? DraftPath) LoadSession(
        string? requestedPath, string? draftRoot, string? defaultPlanPath)
    {
        var source = requestedPath ?? defaultPlanPath ?? DefaultPlanPath;
        var basePlan = PlanLoader.Load(source);
        var baseSession = new Session(basePlan);
        var draft = PlanStorage.DraftPath(baseSession, draftRoot);
        if (File.Exists(draft))
        {
            var saved = PlanLoader.Load(draft);
            if ((string?)saved.Metadata["id"] == (string?)basePlan.Metadata["id"])
            {
                SyncInputPhases(basePlan, saved);
                return (new Session(saved), source, draft);
            }
        }
        return (baseSession, source, null);
    }

    internal static void SyncInputPhases(Plan sourcePlan, Plan draftPlan)
    {
        if (sourcePlan.Inputs["recovery_domains"] is { } domains && draftPlan.Inputs["recovery_domains"] is null)
            draftPlan.Inputs["recovery_domains"] = domains.DeepClone();
        foreach (var (name, sourceDef) in sourcePlan.Inputs)
        {
            if (sourceDef?["phase"] is { } phase && draftPlan.Inputs[name] is JsonObject draftDef && draftDef["phase"] is null)
                draftDef["phase"] = phase.DeepClone();
        }
        foreach (var sourceStep in sourcePlan.Steps)
        {
            var uses = (string?)sourceStep?["uses"];
            if (uses is null || !uses.EndsWith("/initialize", StringComparison.Ordinal)) continue;
            if ((string?)sourceStep?["with"]?["authConfig"]?["method"] != "cloudflare-cli") continue;
            var draftStep = draftPlan.Steps.FirstOrDefault(step => (string?)step?["uses"] == uses);
            if (draftStep?["with"]?["authConfig"] is JsonObject draftAuth &&
                (string?)draftAuth["method"] == "cloudflare-api-token")
            {
                draftAuth["method"] = "cloudflare-cli";
                draftAuth.Remove("parameters");
            }
        }
    }

    private static void ApplyOptions(Session session, ParsedArgs options)
    {
        if (options.Hosting is not null)
        {
            var hostingProvider = HostingSetup.Providers(session.Plan).FirstOrDefault();
            if (hostingProvider.Value is null)
                throw new InvalidDataException("This plan does not declare a configurable native-cli hosting provider.");
            var (provider, cli) = ResolveHosting(options.Hosting);
            HostingSetup.Configure(hostingProvider.Value, provider, cli);
        }

        if (options.Account is not null)
        {
            SetValidatedInput(session, "cloudflare_account_id", options.Account);
            session.ApplyCloudflareAccountDefaults(options.Account);
        }

        if (options.R2Endpoint is not null)
            SetValidatedInput(session, "r2_endpoint", options.R2Endpoint);

        if (options.SecretsAccount is not null)
        {
            if (Session.ValidateCloudflareAccountId(options.SecretsAccount) is { } err)
                throw new InvalidDataException($"Invalid --secrets-account: {err}");
            foreach (var (name, vault) in session.Vaults.ToArray())
                if (Session.IsCloudflareVault(vault))
                    session.Vaults[name] = vault with { AccountId = options.SecretsAccount };
        }

        if (options.Zone is not null) SetValidatedInput(session, "cloudflare_zone_id", options.Zone);
        if (options.Region is not null) SetValidatedInput(session, "target_region", options.Region);
        if (options.Size is not null) SetValidatedInput(session, "target_size", options.Size);
        if (options.Image is not null) SetValidatedInput(session, "target_image", options.Image);

        foreach (var (key, value) in options.Sets)
            SetValidatedInput(session, key, value);
    }

    private static (string Provider, string Cli) ResolveHosting(string spec)
    {
        var colon = spec.IndexOf(':');
        if (colon > 0) return (spec[..colon].Trim(), spec[(colon + 1)..].Trim());
        var known = HostingSetup.Choices.FirstOrDefault(choice =>
            string.Equals(choice.Provider, spec, StringComparison.OrdinalIgnoreCase));
        if (known is not null) return (known.Provider, known.Executable);
        throw new InvalidDataException(
            $"Unknown hosting provider '{spec}'. Use cloudflare, hetzner, digitalocean, or <provider>:<cli>.");
    }

    private static void SetValidatedInput(Session session, string name, string rawValue)
    {
        if (session.Plan.Inputs[name] is not { } definition)
            throw new InvalidDataException($"Unknown plan input '{name}'.");
        var type = (string)definition["type"]!;
        var encoded = type is "string" or "path" or "ip" ? JsonSerializer.Serialize(rawValue) : rawValue;
        if (Session.ValidateInput(type, true, encoded, (string?)definition["pattern"]) is { } error)
            throw new InvalidDataException($"Invalid value for {name}: {error}");
        session.Inputs[name] = encoded;
    }

    private static async Task<CliResult> RunInitAsync(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath)
    {
        var options = Parse(args);
        var (session, sourcePath, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);

        if (!options.HasConfigFlags && !options.Json && AnsiConsole.Profile.Capabilities.Interactive)
        {
            await PlanSetupWizard.OpenAsync(session, environment);
            return new CliResult("", 0);
        }

        ApplyOptions(session, options);
        var savedPath = PlanStorage.SaveDraft(session, options.DraftRoot);
        var checks = session.Check(toolExists, readEnvironment);
        var remaining = PlanSetupWizard.Tasks(session, checks);

        if (options.Json)
        {
            return new CliResult(JsonSerializer.Serialize(new
            {
                plan = (string?)session.Plan.Metadata["id"],
                source = sourcePath,
                savedDraft = savedPath,
                ready = remaining.Count == 0,
                remainingSetup = remaining.Select(task => new { task.Kind, task.Label })
            }), 0);
        }

        var lines = new List<string> { $"Saved pilot-light config: {savedPath}" };
        if (remaining.Count == 0)
            lines.Add("Status: ready. Next: run 'drtui status' or 'drtui test --dry-run'.");
        else
        {
            lines.Add($"Remaining setup ({remaining.Count}): " +
                string.Join(", ", remaining.Select(task => task.Label)));
            lines.Add("Next: pass remaining flags to 'drtui init' or run 'drtui status'.");
        }
        return new CliResult(string.Join(Environment.NewLine, lines), 0);
    }

    private static CliResult RunStatus(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath)
    {
        var options = Parse(args);
        var (session, sourcePath, draftPath) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        var checks = session.Check(toolExists, readEnvironment);
        var setupTasks = PlanSetupWizard.Tasks(session, checks);
        var tools = checks.Where(check => check.Label.StartsWith("CLI ", StringComparison.Ordinal)).ToArray();
        var auth = checks.Where(check => check.Label.StartsWith("Environment ", StringComparison.Ordinal)).ToArray();
        var compatibility = checks.Where(check => check.Label.StartsWith("target compatibility ", StringComparison.Ordinal) &&
            check.Error is not null).ToArray();
        var recoveryInputs = session.Plan.Inputs
            .Where(item => Session.InputPhase(item.Value) == "recovery")
            .Select(item => new
            {
                name = item.Key,
                configured = session.Inputs.ContainsKey(item.Key)
            })
            .OrderBy(item => item.name, StringComparer.Ordinal)
            .ToArray();

        var configMissing = setupTasks.Where(task => task.Kind is "hosting" or "field" or "guidance").ToArray();
        var missingTools = tools.Where(check => check.Error is not null).ToArray();
        var missingAuth = auth.Where(check => check.Error is not null).ToArray();
        var ready = setupTasks.Count == 0 && compatibility.Length == 0;
        var planId = (string?)session.Plan.Metadata["id"] ?? "";
        var effectiveStateRoot = options.StateRoot ?? (options.DraftRoot is not null ? Path.Combine(options.DraftRoot, "wet-runs") : null);
        var activeWetRun = !string.IsNullOrWhiteSpace(planId) ? WetRunState.Load(planId, effectiveStateRoot) : null;
        var domainsValid = checks.FirstOrDefault(c => c.Label == "input recovery_domains")?.Error is null;
        var configuredDomains = domainsValid ? WetRunRunner.ConfiguredHostnames(session) : [];
        var wildcardDomains = domainsValid ? WetRunRunner.ConfiguredWildcardDomains(session) : [];

        if (options.Json)
        {
            return new CliResult(JsonSerializer.Serialize(new
            {
                environment = environment.State.ToString().ToUpperInvariant(),
                plan = planId,
                name = (string?)session.Plan.Metadata["name"],
                version = (string?)session.Plan.Metadata["version"],
                source = sourcePath,
                draft = draftPath,
                ready,
                liveExecution = false,
                domains = configuredDomains,
                wildcardDomains,
                activeWetRun = activeWetRun is null ? null : new
                {
                    instanceId = activeWetRun.InstanceId,
                    instanceName = activeWetRun.InstanceName,
                    provider = activeWetRun.Provider,
                    ip = activeWetRun.InstanceIp,
                    hostnames = activeWetRun.Hostnames,
                    hostsApplied = activeWetRun.HostsApplied
                },
                missingSetup = setupTasks.Select(task => new
                {
                    task.Kind,
                    task.Label,
                    reason = task.Field?.Error ?? checks.FirstOrDefault(c => c.Label == task.Label)?.Error
                }),
                compatibility = compatibility.Select(c => new { c.Label, c.Error }),
                tools = tools.Select(t => new { tool = t.Label[4..], ok = t.Error is null }),
                auth = auth.Select(a => new { variable = a.Label[12..], ok = a.Error is null }),
                recoveryInputs
            }), ready ? 0 : 1);
        }

        var lines = new List<string>
        {
            $"Plan:      {(string?)session.Plan.Metadata["name"]} ({planId} v{(string?)session.Plan.Metadata["version"]})",
            $"Env:       {environment.State.ToString().ToUpperInvariant()}" + (draftPath is not null ? $"  (draft: {draftPath})" : ""),
            $"Config:    {(configMissing.Length == 0 ? "OK" : $"MISSING ({string.Join(", ", configMissing.Select(t => t.Label))})")}",
            $"Tools:     {(missingTools.Length == 0 ? "OK" : $"MISSING ({string.Join(", ", missingTools.Select(t => t.Label[4..]))})")}",
            $"Auth:      {(missingAuth.Length == 0 ? "OK" : $"MISSING ({string.Join(", ", missingAuth.Select(a => a.Label[12..]))})")}"
        };
        if (configuredDomains.Count > 0 || wildcardDomains.Count > 0)
        {
            var allDomains = configuredDomains.Concat(wildcardDomains);
            lines.Add($"Domains:   {string.Join(", ", allDomains)}");
        }
        if (activeWetRun is not null)
        {
            lines.Add($"Wet Run:   ACTIVE ({activeWetRun.InstanceName} @ {activeWetRun.InstanceIp}; run 'drtui teardown' to clean up)");
        }
        if (recoveryInputs.Length > 0)
        {
            var setCount = recoveryInputs.Count(item => item.configured);
            lines.Add($"Snapshots: {setCount}/{recoveryInputs.Length} set (resolved at test/failover time)");
        }
        foreach (var blocker in compatibility)
            lines.Add($"Target:    INCOMPATIBLE ({blocker.Error})");
        if (options.Verbose)
            lines.Add("Execution: dry-run & DAG validation ready; live provider host not yet implemented.");
        lines.Add(ready
            ? "Next:      run 'drtui test --dry-run' to rehearse the pilot light."
            : "Next:      run 'drtui init' to finish missing pilot-light settings.");

        return new CliResult(string.Join(Environment.NewLine, lines), ready ? 0 : 1);
    }

    private static async Task<CliResult> RunTestAsync(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        var options = Parse(args);
        if (options.Teardown)
            return await ExecuteTeardownAsync(options, defaultPlanPath, runCommand);
        if (options.WetRun)
            return await ExecuteWetRunAsync(options, environment, toolExists, readEnvironment, defaultPlanPath, runCommand);

        if (!options.DryRun && !options.Json && !options.HasConfigFlags && options.ToStep is null &&
            AnsiConsole.Profile.Capabilities.Interactive)
        {
            var exitCode = await GuidedDrTest.RunAsync(environment, options.PlanPath, options.DraftRoot,
                toolExists: toolExists, hostsFilePath: options.HostsFile, wetRunStateRoot: options.StateRoot, runCommand: runCommand);
            return new CliResult("", exitCode);
        }

        var (session, _, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        ApplyOptions(session, options);

        var orderedIds = ResolveExecutionSteps(session.Plan, options.ToStep);
        var checks = session.Check(toolExists, readEnvironment);
        var missingSetup = PlanSetupWizard.Tasks(session, checks)
            .Where(task => task.Kind is "hosting" or "field" or "guidance")
            .ToArray();
        var compatibility = checks.Where(check => check.Label.StartsWith("target compatibility ", StringComparison.Ordinal) &&
            check.Error is not null).ToArray();

        var stepMap = session.Plan.Steps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);
        var steps = orderedIds.Select(id =>
        {
            var step = stepMap[id];
            var uses = (string?)step["uses"] ?? "";
            var name = (string?)step["name"] ?? id;
            var tx = (string?)step["transaction"];
            var layer = session.Plan.LayerOfStep(id)?.Id;
            return new { id, name, uses, transaction = tx, layer, status = "dry-run-ok" };
        }).ToArray();

        var ok = missingSetup.Length == 0;
        var mode = "dry-run";
        var domainsValid = checks.FirstOrDefault(c => c.Label == "input recovery_domains")?.Error is null;
        var configuredDomains = domainsValid ? WetRunRunner.ConfiguredHostnames(session, options.Hosts) : [];
        var wildcardDomains = domainsValid ? WetRunRunner.ConfiguredWildcardDomains(session) : [];
        R2PreflightResult? r2Preflight = null;
        if (ok && (toolExists is null || runCommand is not null))
        {
            r2Preflight = await WetRunRunner.VerifyR2PreflightAsync(session, runCommand: runCommand);
            if (r2Preflight.Checked && !r2Preflight.Ok) ok = false;
        }

        if (options.Json)
        {
            return new CliResult(JsonSerializer.Serialize(new
            {
                mode,
                environment = environment.State.ToString().ToUpperInvariant(),
                plan = (string?)session.Plan.Metadata["id"],
                toStep = options.ToStep,
                ok,
                missingSetup = missingSetup.Select(t => t.Label),
                notes = compatibility.Select(c => c.Error),
                domains = configuredDomains,
                wildcardDomains,
                r2Preflight = r2Preflight is { Checked: true } ? new { r2Preflight.Ok, r2Preflight.Detail, r2Preflight.Error } : null,
                stepsExecuted = steps.Length,
                steps
            }), ok ? 0 : 1);
        }

        var lines = new List<string>
        {
            $"Pilot-light test ({mode}): {(string?)session.Plan.Metadata["id"]}" +
                (options.ToStep is not null ? $" (up to '{options.ToStep}')" : "")
        };
        if (missingSetup.Length > 0)
        {
            lines.Add("Blocked — missing setup: " + string.Join(", ", missingSetup.Select(t => t.Label)));
            return new CliResult(string.Join(Environment.NewLine, lines), 1);
        }

        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            var layerPrefix = step.layer is not null ? $"[{step.layer}] " : "";
            var txSuffix = step.transaction is not null ? $" [tx:{step.transaction}]" : "";
            lines.Add($"  {index + 1}. [OK] {layerPrefix}{step.id} ({step.uses}){txSuffix}");
        }
        if (r2Preflight is { Checked: true })
        {
            lines.Add(r2Preflight.Ok
                ? $"R2 storage preflight: OK ({r2Preflight.Detail})"
                : $"R2 storage preflight: FAIL — {r2Preflight.Error ?? r2Preflight.Detail}");
        }
        if (configuredDomains.Count > 0)
            lines.Add($"Recovery domains (local hosts target): {string.Join(", ", configuredDomains)}");
        if (wildcardDomains.Count > 0)
            lines.Add($"Wildcard domains (not written directly to hosts file; map concrete subdomains via manifest or --host): {string.Join(", ", wildcardDomains)}");
        if (configuredDomains.Count == 0 && wildcardDomains.Count == 0)
            lines.Add("Recovery domains: none configured (run setup -> Recovery domains to discover via cf, or pass --host during wet-run)");
        foreach (var note in compatibility)
            lines.Add("Note: " + note.Error);
        lines.Add(ok
            ? $"PASS: {steps.Length} step(s) validated in dry-run (no infrastructure or DNS changed)."
            : "FAIL: Dry-run preflight failed.");
        return new CliResult(string.Join(Environment.NewLine, lines), ok ? 0 : 1);
    }

    private static async Task<CliResult> RunWetRunAsync(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        var options = Parse(args);
        if (options.Teardown)
            return await ExecuteTeardownAsync(options, defaultPlanPath, runCommand);
        return await ExecuteWetRunAsync(options, environment, toolExists, readEnvironment, defaultPlanPath, runCommand);
    }

    private static async Task<CliResult> RunTeardownAsync(
        string[] args,
        string? defaultPlanPath,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        var options = Parse(args);
        return await ExecuteTeardownAsync(options, defaultPlanPath, runCommand);
    }

    private static async Task<CliResult> ExecuteWetRunAsync(
        ParsedArgs options,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        var (session, _, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        ApplyOptions(session, options);

        if (options.DryRun)
        {
            var (wetStepIds, skippedCutover) = WetRunRunner.PartitionSteps(session.Plan, options.ToStep);
            var checks = session.Check(toolExists, readEnvironment);
            var missingAll = PlanSetupWizard.Tasks(session, checks, includeRecoveryInputs: true).ToArray();
            var compatibility = checks.Where(c =>
                c.Label.StartsWith("target compatibility ", StringComparison.Ordinal) && c.Error is not null).ToArray();
            var ready = missingAll.Length == 0 && compatibility.Length == 0;
            var domainsValid = checks.FirstOrDefault(c => c.Label == "input recovery_domains")?.Error is null;
            var configuredHosts = domainsValid ? WetRunRunner.ConfiguredHostnames(session, options.Hosts) : [];
            var wildcardDomains = domainsValid ? WetRunRunner.ConfiguredWildcardDomains(session) : [];
            R2PreflightResult? r2Preflight = null;
            if (ready && (toolExists is null || runCommand is not null))
            {
                r2Preflight = await WetRunRunner.VerifyR2PreflightAsync(session, runCommand: runCommand);
                if (r2Preflight.Checked && !r2Preflight.Ok) ready = false;
            }

            if (options.Json)
            {
                return new CliResult(JsonSerializer.Serialize(new
                {
                    mode = "wet-run-dry-run",
                    environment = environment.State.ToString().ToUpperInvariant(),
                    plan = (string?)session.Plan.Metadata["id"],
                    ready,
                    missing = missingAll.Select(t => t.Label),
                    compatibility = compatibility.Select(c => c.Error),
                    r2Preflight = r2Preflight is { Checked: true } ? new { r2Preflight.Ok, r2Preflight.Detail, r2Preflight.Error } : null,
                    steps = wetStepIds,
                    skippedCutoverSteps = skippedCutover,
                    hostsFile = options.HostsFile ?? HostsFileManager.DefaultPath(),
                    hosts = configuredHosts,
                    wildcardDomains
                }), ready ? 0 : 1);
            }

            if (!ready)
            {
                var reasons = missingAll.Select(t => t.Label).Concat(compatibility.Select(c => c.Error!));
                if (r2Preflight is { Checked: true, Ok: false })
                    reasons = reasons.Append(r2Preflight.Error ?? r2Preflight.Detail);
                return new CliResult("Wet run preview blocked: " + string.Join(", ", reasons), 1);
            }

            var previewLines = new List<string>
            {
                $"Wet run preview: {(string?)session.Plan.Metadata["id"]}",
                $"  Steps to execute ({wetStepIds.Length}): {string.Join(" -> ", wetStepIds)}",
                $"  Public cutover steps skipped ({skippedCutover.Length}): {string.Join(", ", skippedCutover)}",
                $"  Local hosts file target: {options.HostsFile ?? HostsFileManager.DefaultPath()}"
            };
            if (r2Preflight is { Checked: true })
                previewLines.Add($"  R2 storage preflight: OK ({r2Preflight.Detail})");
            if (configuredHosts.Count > 0)
                previewLines.Add($"  Configured hostnames (manifest hostnames added during execution): {string.Join(", ", configuredHosts)}");
            else
                previewLines.Add("  Configured hostnames: none (manifest routes or --host will be used during execution)");
            if (wildcardDomains.Count > 0)
                previewLines.Add($"  Wildcard domains (not written directly to hosts file; map concrete subdomains via manifest or --host): {string.Join(", ", wildcardDomains)}");
            return new CliResult(string.Join(Environment.NewLine, previewLines), 0);
        }

        var effectiveStateRoot = options.StateRoot ?? (options.DraftRoot is not null ? Path.Combine(options.DraftRoot, "wet-runs") : null);
        var result = await WetRunRunner.ExecuteAsync(
            session,
            new WetRunOptions(
                ToStep: options.ToStep,
                Hostnames: options.Hosts,
                HostsFilePath: options.HostsFile,
                StateRoot: effectiveStateRoot,
                RunCommand: runCommand,
                ToolExists: toolExists,
                ReadEnvironment: readEnvironment));

        if (options.Json)
        {
            return new CliResult(JsonSerializer.Serialize(new
            {
                mode = "wet-run",
                environment = environment.State.ToString().ToUpperInvariant(),
                plan = (string?)session.Plan.Metadata["id"],
                ok = result.Success,
                error = result.Error,
                instance = result.Record is null ? null : new
                {
                    id = result.Record.InstanceId,
                    name = result.Record.InstanceName,
                    provider = result.Record.Provider,
                    ip = result.Record.InstanceIp,
                    region = result.Record.Region,
                    size = result.Record.Size,
                    image = result.Record.Image
                },
                hostsUpdate = result.HostsUpdate is null ? null : new
                {
                    applied = result.HostsUpdate.Applied,
                    path = result.HostsUpdate.Path,
                    ip = result.HostsUpdate.IpAddress,
                    hostnames = result.HostsUpdate.Hostnames,
                    error = result.HostsUpdate.Error
                },
                wildcardDomains = result.WildcardDomains ?? [],
                steps = result.Steps.Select(s => new { s.Id, s.Name, s.Uses, s.Success, s.Detail }),
                skippedCutoverSteps = result.SkippedCutoverSteps
            }), result.Success ? 0 : 1);
        }

        var lines = new List<string> { $"Pilot-light wet run: {(string?)session.Plan.Metadata["id"]}" };
        for (var i = 0; i < result.Steps.Count; i++)
        {
            var step = result.Steps[i];
            var status = step.Success ? "OK" : "FAIL";
            lines.Add($"  {i + 1}. [{status}] {step.Id} ({step.Uses}) — {step.Detail}");
        }

        if (!result.Success)
        {
            lines.Add($"FAIL: {result.Error}");
            if (result.Record is not null)
                lines.Add($"Standby instance '{result.Record.InstanceName}' ({result.Record.InstanceIp}) was provisioned. Run 'drtui teardown' to clean it up.");
            return new CliResult(string.Join(Environment.NewLine, lines), 1);
        }

        if (result.Record is not null)
        {
            lines.Add($"Standby instance: {result.Record.InstanceName} ({result.Record.Provider}, ip: {result.Record.InstanceIp})");
            if (result.HostsUpdate is { Applied: true })
                lines.Add($"Local hosts file updated ({result.HostsUpdate.Path}): {string.Join(", ", result.HostsUpdate.Hostnames)} -> {result.HostsUpdate.IpAddress}");
            else if (result.HostsUpdate is { Applied: false, Error: not null })
                lines.Add($"Warning — hosts file not updated: {result.HostsUpdate.Error}");
            if (result.WildcardDomains is { Count: > 0 })
                lines.Add($"Wildcard domains (not written directly to hosts file; map concrete subdomains via manifest or --host): {string.Join(", ", result.WildcardDomains)}");
            lines.Add("Test your spun-up remote instance now (production DNS was NOT changed).");
            lines.Add("When confirmed, run 'drtui teardown' (or 'drtui test --teardown') to destroy the instance and revert your hosts file.");
        }

        return new CliResult(string.Join(Environment.NewLine, lines), 0);
    }

    private static async Task<CliResult> ExecuteTeardownAsync(
        ParsedArgs options,
        string? defaultPlanPath,
        Func<System.Diagnostics.ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand)
    {
        var (session, _, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        var planId = (string?)session.Plan.Metadata["id"] ?? "";
        var effectiveStateRoot = options.StateRoot ?? (options.DraftRoot is not null ? Path.Combine(options.DraftRoot, "wet-runs") : null);
        var record = WetRunState.Load(planId, effectiveStateRoot);

        if (record is null)
        {
            if (options.Json)
            {
                return new CliResult(JsonSerializer.Serialize(new
                {
                    mode = "teardown",
                    plan = planId,
                    ok = false,
                    error = $"No active wet run found for plan '{planId}'."
                }), 1);
            }
            return new CliResult($"No active wet run found for plan '{planId}'.", 1);
        }

        var teardown = await WetRunRunner.TeardownAsync(
            record,
            new WetRunTeardownOptions(StateRoot: effectiveStateRoot, RunCommand: runCommand));

        if (options.Json)
        {
            return new CliResult(JsonSerializer.Serialize(new
            {
                mode = "teardown",
                plan = planId,
                ok = teardown.Success,
                instanceId = record.InstanceId,
                instanceName = record.InstanceName,
                instanceDestroyed = teardown.InstanceDestroyed,
                hostsReverted = teardown.HostsRevert.Reverted,
                hostsHadEntries = teardown.HostsRevert.HadEntries,
                hostsFile = teardown.HostsRevert.Path,
                error = teardown.Error,
                log = teardown.Log
            }), teardown.Success ? 0 : 1);
        }

        var lines = new List<string> { $"Wet-run teardown: {planId} ({record.InstanceName})" };
        foreach (var entry in teardown.Log)
            lines.Add("  - " + entry);
        lines.Add(teardown.Success
            ? "PASS: Standby instance destroyed and local hosts file reverted."
            : $"FAIL: {teardown.Error}");

        return new CliResult(string.Join(Environment.NewLine, lines), teardown.Success ? 0 : 1);
    }

    private static CliResult RunBackup(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath)
    {
        var options = Parse(args);
        var (session, _, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        ApplyOptions(session, options);

        var backupSteps = session.Plan.BackupSteps;
        if (backupSteps.Count == 0)
            return FormatError(options.Json, "This plan does not declare layered backup steps (requires apiVersion: drtui.io/v1alpha2 with layer backup definitions).");

        var orderedIds = PlanLoader.ValidateDependencies(backupSteps);
        var stepMap = backupSteps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);
        var steps = orderedIds.Select(id =>
        {
            var step = stepMap[id];
            return new
            {
                id,
                name = (string?)step["name"] ?? id,
                uses = (string?)step["uses"] ?? "",
                layer = session.Plan.LayerOfStep(id, backup: true)?.Id
            };
        }).ToArray();

        if (options.DryRun)
        {
            if (options.Json)
            {
                return new CliResult(JsonSerializer.Serialize(new
                {
                    mode = "backup-dry-run",
                    environment = environment.State.ToString().ToUpperInvariant(),
                    plan = (string?)session.Plan.Metadata["id"],
                    apiVersion = session.Plan.ApiVersion,
                    ok = true,
                    stepsCount = steps.Length,
                    steps
                }), 0);
            }

            var lines = new List<string>
            {
                $"Layered backup preview: {(string?)session.Plan.Metadata["id"]} ({session.Plan.ApiVersion})"
            };
            for (var i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                var layerPrefix = step.layer is not null ? $"[{step.layer}] " : "";
                lines.Add($"  {i + 1}. [OK] {layerPrefix}{step.id} ({step.uses}) — {step.name}");
            }
            lines.Add($"PASS: {steps.Length} backup step(s) validated across {session.Plan.Layers.Count(l => l.BackupSteps.Count > 0)} layer(s).");
            return new CliResult(string.Join(Environment.NewLine, lines), 0);
        }

        return FormatError(options.Json, "DR_ERR_05: Provider host not implemented; live backup execution is unavailable.");
    }

    private static CliResult RunFailover(
        string[] args,
        DrEnvironment environment,
        Func<string, bool>? toolExists,
        Func<string, string?>? readEnvironment,
        string? defaultPlanPath)
    {
        var options = Parse(args);
        var (session, _, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        ApplyOptions(session, options);

        var orderedIds = ResolveExecutionSteps(session.Plan, options.ToStep);
        var checks = session.Check(toolExists, readEnvironment);
        var missingAll = PlanSetupWizard.Tasks(session, checks, includeRecoveryInputs: true).ToArray();
        var compatibility = checks.Where(check => check.Label.StartsWith("target compatibility ", StringComparison.Ordinal) &&
            check.Error is not null).ToArray();

        if (options.DryRun)
        {
            var ready = missingAll.Length == 0 && compatibility.Length == 0;
            var domainsValid = checks.FirstOrDefault(c => c.Label == "input recovery_domains")?.Error is null;
            var configuredDomains = domainsValid ? WetRunRunner.ConfiguredHostnames(session, options.Hosts) : [];
            var wildcardDomains = domainsValid ? WetRunRunner.ConfiguredWildcardDomains(session) : [];
            if (options.Json)
            {
                return new CliResult(JsonSerializer.Serialize(new
                {
                    mode = "failover-dry-run",
                    environment = environment.State.ToString().ToUpperInvariant(),
                    plan = (string?)session.Plan.Metadata["id"],
                    ready,
                    missing = missingAll.Select(t => t.Label),
                    compatibility = compatibility.Select(c => c.Error),
                    domains = configuredDomains,
                    wildcardDomains,
                    steps = orderedIds
                }), ready ? 0 : 1);
            }

            if (!ready)
            {
                var reasons = missingAll.Select(t => t.Label).Concat(compatibility.Select(c => c.Error!));
                return new CliResult("Failover dry-run blocked: " + string.Join(", ", reasons), 1);
            }
            var summary = $"Failover dry-run ready: {orderedIds.Length} step(s) validated ({string.Join(" -> ", orderedIds)}).";
            if (configuredDomains.Count > 0 || wildcardDomains.Count > 0)
            {
                var all = configuredDomains.Concat(wildcardDomains);
                summary += $"{Environment.NewLine}Recovery domains: {string.Join(", ", all)}";
            }
            return new CliResult(summary, 0);
        }

        if (environment.FailoverError is { } localError)
            return FormatError(options.Json, localError, "--force");
        if (!options.Force)
            return FormatError(options.Json, "DR_ERR_04: Production actions require --force and confirmation.", "--force");
        if (missingAll.Length > 0 || compatibility.Length > 0)
        {
            var reasons = missingAll.Select(t => t.Label).Concat(compatibility.Select(c => c.Error!));
            return FormatError(options.Json, "Failover blocked: " + string.Join(", ", reasons));
        }
        return FormatError(options.Json, "DR_ERR_05: Provider host not implemented; live recovery is unavailable.", "--force");
    }

    private static CliResult RunRollback(string[] args, DrEnvironment environment, string? defaultPlanPath)
    {
        var options = Parse(args);
        var (session, _, _) = LoadSession(options.PlanPath, options.DraftRoot, defaultPlanPath);
        var orderedIds = PlanLoader.ValidateDependencies(session.Plan.Steps);
        var stepMap = session.Plan.Steps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);
        var rollbackSteps = orderedIds
            .Where(id => stepMap[id]["transaction"] is not null)
            .Reverse()
            .Select(id => new { id, uses = (string?)stepMap[id]["uses"] ?? "", transaction = (string)stepMap[id]["transaction"]! })
            .ToArray();

        if (options.DryRun)
        {
            if (options.Json)
            {
                return new CliResult(JsonSerializer.Serialize(new
                {
                    mode = "rollback-dry-run",
                    plan = (string?)session.Plan.Metadata["id"],
                    steps = rollbackSteps
                }), 0);
            }
            if (rollbackSteps.Length == 0)
                return new CliResult("No transactional rollback steps declared in this plan.", 0);
            var lines = new List<string> { $"Rollback dry-run ({rollbackSteps.Length} transactional step(s), reverse order):" };
            foreach (var step in rollbackSteps)
                lines.Add($"  - {step.id} ({step.uses}) [tx:{step.transaction}]");
            return new CliResult(string.Join(Environment.NewLine, lines), 0);
        }

        if (environment.FailoverError is { } localError)
            return FormatError(options.Json, localError, "--force");
        if (!options.Force)
            return FormatError(options.Json, "DR_ERR_04: Production actions require --force and confirmation.", "--force");
        return FormatError(options.Json, "DR_ERR_05: Provider host not implemented; live recovery is unavailable.", "--force");
    }

    internal static string[] ResolveExecutionSteps(Plan plan, string? toStep)
    {
        var ordered = PlanLoader.ValidateDependencies(plan.Steps);
        if (string.IsNullOrWhiteSpace(toStep)) return ordered;

        var stepMap = plan.Steps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);
        if (!stepMap.ContainsKey(toStep))
            throw new InvalidDataException($"Unknown step '{toStep}'.");

        var closure = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(toStep);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!closure.Add(current)) continue;
            foreach (var dep in stepMap[current]["needs"]?.AsArray() ?? new JsonArray())
                stack.Push((string)dep!);
        }
        return ordered.Where(closure.Contains).ToArray();
    }

    private static CliResult FormatError(bool json, string message, string? requiredFlag = null) =>
        json
            ? new CliResult(JsonSerializer.Serialize(new { error = message, requiredFlag }), 1)
            : new CliResult(message, 1);
}
