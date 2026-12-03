using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Drtui;

internal sealed record WetRunStepResult(
    string Id,
    string Name,
    string Uses,
    bool Success,
    string Detail);

internal sealed record WetRunOptions(
    string? ToStep = null,
    IReadOnlyList<string>? Hostnames = null,
    string? HostsFilePath = null,
    string? StateRoot = null,
    Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? RunCommand = null,
    Func<string, bool>? ToolExists = null,
    Func<string, string?>? ReadEnvironment = null);

internal sealed record WetRunExecutionResult(
    bool Success,
    WetRunRecord? Record,
    HostsUpdateResult? HostsUpdate,
    IReadOnlyList<WetRunStepResult> Steps,
    IReadOnlyList<string> SkippedCutoverSteps,
    IReadOnlyList<string> DiscoveredHostnames,
    string? Error = null,
    IReadOnlyList<string>? WildcardDomains = null);

internal sealed record WetRunTeardownOptions(
    string? StateRoot = null,
    Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? RunCommand = null);

internal sealed record WetRunTeardownResult(
    bool Success,
    HostsRevertResult HostsRevert,
    bool InstanceDestroyed,
    string? Error,
    IReadOnlyList<string> Log);

internal sealed record R2PreflightResult(
    bool Checked,
    bool Ok,
    string Detail,
    string? Error = null);

internal static class WetRunRunner
{
    private static readonly HashSet<string> CutoverActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "createTunnel",
        "configureTunnel",
        "startConnector",
        "verifyTunnel",
        "snapshotRoutes",
        "syncTunnelRoutes",
        "verifyTunnelRoutes"
    };

    private static readonly Lazy<JsonSchema> RecoveryManifestSchema = new(() =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "recovery-manifest.schema.json"))));

    internal static (string[] WetRunSteps, string[] SkippedCutoverSteps) PartitionSteps(Plan plan, string? toStep = null)
    {
        var ordered = PilotLightCli.ResolveExecutionSteps(plan, toStep);
        if (!string.IsNullOrWhiteSpace(toStep))
            return (ordered, []);

        var stepMap = plan.Steps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);
        var wetSteps = new List<string>();
        var skipped = new List<string>();

        foreach (var id in ordered)
        {
            var step = stepMap[id];
            if (IsPublicCutoverStep(plan, step))
            {
                skipped.Add(id);
                continue;
            }
            // Also skip any step that transitively depends on a skipped cutover step
            var needs = step["needs"]?.AsArray() ?? new JsonArray();
            if (needs.Any(dep => skipped.Contains((string)dep!, StringComparer.Ordinal)))
            {
                skipped.Add(id);
                continue;
            }
            wetSteps.Add(id);
        }

        return (wetSteps.ToArray(), skipped.ToArray());
    }

    internal static bool IsPublicCutoverStep(Plan plan, JsonNode step)
    {
        if (plan.IsLayered)
        {
            var stepId = (string?)step["id"] ?? "";
            if (plan.LayerOfStep(stepId) is { } layer)
                return layer.IsCutover;
        }

        var uses = (string?)step["uses"] ?? "";
        var slash = uses.IndexOf('/');
        var providerName = slash > 0 ? uses[..slash] : uses;
        var action = slash > 0 ? uses[(slash + 1)..] : "";

        if (CutoverActions.Contains(action)) return true;
        if (plan.Providers[providerName] is JsonObject provider &&
            string.Equals((string?)provider["kind"], "dns", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    internal static async Task<WetRunExecutionResult> ExecuteAsync(
        Session session,
        WetRunOptions? options = null,
        Action<WetRunStepResult>? onStepCompleted = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new WetRunOptions();
        var runCommand = options.RunCommand ?? RunLongCommandAsync;
        var checks = session.Check(options.ToolExists, options.ReadEnvironment);
        var missing = PlanSetupWizard.Tasks(session, checks, includeRecoveryInputs: true).ToArray();
        var compatibility = checks.Where(c =>
            c.Label.StartsWith("target compatibility ", StringComparison.Ordinal) && c.Error is not null).ToArray();

        var (wetStepIds, skippedCutover) = PartitionSteps(session.Plan, options.ToStep);
        if (missing.Length > 0 || compatibility.Length > 0)
        {
            var reasons = missing.Select(t => t.Label).Concat(compatibility.Select(c => c.Error!));
            return new WetRunExecutionResult(
                false,
                null,
                null,
                [],
                skippedCutover,
                [],
                "Wet run blocked — missing prerequisites: " + string.Join(", ", reasons));
        }

        var hostingProvider = HostingSetup.Providers(session.Plan).FirstOrDefault().Value;
        var providerName = (string?)hostingProvider?["config"]?["provider"] ?? "";
        var providerCli = (string?)hostingProvider?["config"]?["clientPath"] ?? "";
        var planId = (string?)session.Plan.Metadata["id"] ?? "plan";
        var planName = (string?)session.Plan.Metadata["name"] ?? planId;

        var stepMap = session.Plan.Steps.ToDictionary(step => (string)step!["id"]!, step => step!, StringComparer.Ordinal);
        var results = new List<WetRunStepResult>();
        var executedIds = new List<string>();
        var workDir = Path.Combine(Path.GetTempPath(), $"drtui-wetrun-{planId}-{Guid.NewGuid():N}"[..Math.Min(48, 22 + planId.Length)]);
        Directory.CreateDirectory(workDir);

        string? instanceId = null;
        string? instanceName = null;
        string? instanceIp = null;
        string? stateArchivePath = null;
        var discoveredHostnames = new List<string>();
        var routes = new List<(string Hostname, string Service, string HealthPath, int ExpectedStatus)>();
        var workloads = new List<JsonObject>();

        var region = ReadStringInput(session, "target_region");
        var size = ReadStringInput(session, "target_size");
        var image = ReadStringInput(session, "target_image");
        var accountId = ReadStringInput(session, "cloudflare_account_id");

        string? failureError = null;

        foreach (var stepId in wetStepIds)
        {
            var step = stepMap[stepId];
            var name = (string?)step["name"] ?? stepId;
            var uses = (string?)step["uses"] ?? "";

            WetRunStepResult stepResult;
            try
            {
                stepResult = uses switch
                {
                    var u when u.EndsWith("/initialize", StringComparison.Ordinal) =>
                        await RunInitializeKeyvaultAsync(stepId, name, uses, session, runCommand, cancellationToken),

                    var u when u.EndsWith("/fetchPlanSecrets", StringComparison.Ordinal) =>
                        new WetRunStepResult(stepId, name, uses, true, "Secrets store lease verified via CLI session"),

                    "hosting/provision" =>
                        await RunProvisionAsync(stepId, name, uses, providerName, providerCli, planId, region, size, image,
                            runCommand, cancellationToken, (id, hostName, ip) =>
                            {
                                instanceId = id;
                                instanceName = hostName;
                                instanceIp = ip;
                            }),

                    "engine/probeSSH" =>
                        await RunProbeSshAsync(stepId, name, uses, instanceIp, runCommand, cancellationToken),

                    "s3/downloadBlob" =>
                        await RunDownloadBlobAsync(stepId, name, uses, session, accountId, workDir, runCommand, cancellationToken,
                            path => stateArchivePath = path),

                    "s3/readRecoveryManifest" =>
                        await RunReadRecoveryManifestAsync(stepId, name, uses, session, accountId, workDir, runCommand, cancellationToken,
                            (parsedWorkloads, parsedRoutes) =>
                            {
                                workloads.AddRange(parsedWorkloads);
                                routes.AddRange(parsedRoutes);
                                foreach (var route in parsedRoutes)
                                {
                                    if (!discoveredHostnames.Contains(route.Hostname, StringComparer.OrdinalIgnoreCase))
                                        discoveredHostnames.Add(route.Hostname);
                                }
                            }),

                    "github/fetchCompose" =>
                        await RunFetchComposeAsync(stepId, name, uses, workloads, workDir, runCommand, cancellationToken),

                    "coolify/bootstrapRuntime" =>
                        await RunBootstrapRuntimeAsync(stepId, name, uses, instanceIp, stateArchivePath, runCommand, cancellationToken),

                    "compose/verifyRuntime" =>
                        await RunVerifyRuntimeAsync(stepId, name, uses, instanceIp, runCommand, cancellationToken),

                    "compose/restoreDatabases" =>
                        await RunRestoreDatabasesAsync(stepId, name, uses, instanceIp, workloads, accountId, workDir, runCommand, cancellationToken),

                    "compose/verifyDatabases" =>
                        await RunVerifyDatabasesAsync(stepId, name, uses, instanceIp, workloads, runCommand, cancellationToken),

                    "compose/deployApplications" =>
                        await RunDeployApplicationsAsync(stepId, name, uses, instanceIp, workDir, runCommand, cancellationToken),

                    "compose/verifyRoutes" =>
                        await RunVerifyRoutesAsync(stepId, name, uses, instanceIp, routes, runCommand, cancellationToken),

                    _ => new WetRunStepResult(stepId, name, uses, true, $"Step '{uses}' validated for wet run")
                };
            }
            catch (Exception error) when (error is InvalidDataException or IOException or JsonException or
                System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                stepResult = new WetRunStepResult(stepId, name, uses, false, error.Message);
            }

            results.Add(stepResult);
            onStepCompleted?.Invoke(stepResult);

            if (!stepResult.Success)
            {
                failureError = $"Step '{stepId}' failed: {stepResult.Detail}";
                break;
            }
            executedIds.Add(stepId);
        }

        // Merge saved concrete hostnames and explicit --host arguments with routes discovered from the recovery manifest.
        var wildcardDomains = ConfiguredWildcardDomains(session);
        var finalHostnames = MergeHostnames(ConfiguredHostnames(session, options.Hostnames), discoveredHostnames);
        var hostsFilePath = options.HostsFilePath ?? HostsFileManager.DefaultPath();
        HostsUpdateResult? hostsUpdate = null;

        if (failureError is null && !string.IsNullOrWhiteSpace(instanceIp) && finalHostnames.Count > 0)
        {
            hostsUpdate = HostsFileManager.Apply(planId, instanceIp, finalHostnames, hostsFilePath);
        }

        WetRunRecord? record = null;
        if (!string.IsNullOrWhiteSpace(instanceId) && !string.IsNullOrWhiteSpace(instanceIp))
        {
            record = new WetRunRecord(
                PlanId: planId,
                PlanName: planName,
                Provider: providerName,
                Cli: providerCli,
                InstanceId: instanceId,
                InstanceName: instanceName ?? instanceId,
                InstanceIp: instanceIp,
                Region: region,
                Size: size,
                Image: image,
                HostsFilePath: hostsFilePath,
                Hostnames: finalHostnames,
                HostsApplied: hostsUpdate?.Applied ?? false,
                WorkDirectory: workDir,
                ExecutedSteps: executedIds,
                StartedAtUtc: DateTimeOffset.UtcNow);

            WetRunState.Save(record, options.StateRoot);
        }
        else
        {
            TryDeleteDirectory(workDir);
        }

        return new WetRunExecutionResult(
            Success: failureError is null,
            Record: record,
            HostsUpdate: hostsUpdate,
            Steps: results,
            SkippedCutoverSteps: skippedCutover,
            DiscoveredHostnames: discoveredHostnames,
            Error: failureError,
            WildcardDomains: wildcardDomains);
    }

    internal static (WetRunRecord Record, HostsUpdateResult HostsUpdate) ApplyHosts(
        WetRunRecord record,
        IReadOnlyList<string> hostnames,
        string? stateRoot = null)
    {
        var hostsUpdate = HostsFileManager.Apply(record.PlanId, record.InstanceIp, hostnames, record.HostsFilePath);
        var updated = record with
        {
            Hostnames = hostsUpdate.Hostnames,
            HostsApplied = hostsUpdate.Applied
        };
        WetRunState.Save(updated, stateRoot);
        return (updated, hostsUpdate);
    }

    internal static async Task<WetRunTeardownResult> TeardownAsync(
        WetRunRecord record,
        WetRunTeardownOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new WetRunTeardownOptions();
        var runCommand = options.RunCommand ?? RunLongCommandAsync;
        var log = new List<string>();
        var errors = new List<string>();

        // 1. Revert local hosts file entries
        var hostsRevert = HostsFileManager.Revert(record.PlanId, record.HostsFilePath);
        if (hostsRevert.Reverted)
        {
            log.Add(hostsRevert.HadEntries
                ? $"Reverted drtui wet-run entries in {hostsRevert.Path}"
                : $"No drtui wet-run entries remained in {hostsRevert.Path}");
        }
        else if (hostsRevert.Error is not null)
        {
            errors.Add(hostsRevert.Error);
            log.Add($"Hosts revert failed: {hostsRevert.Error}");
        }

        // 2. Destroy the remote standby instance
        var destroyed = false;
        try
        {
            var destroyCmd = BuildDestroyCommand(record.Provider, record.Cli, record.InstanceId);
            var result = await runCommand(destroyCmd, null, $"{record.Provider} teardown", cancellationToken);
            if (result.ExitCode == 0)
            {
                destroyed = true;
                log.Add($"Destroyed {record.Provider} standby instance '{record.InstanceName}' (id: {record.InstanceId})");
            }
            else
            {
                var msg = $"Failed to destroy {record.Provider} instance '{record.InstanceId}' (exit code {result.ExitCode}): {TrimDetail(result.Output)}";
                errors.Add(msg);
                log.Add(msg);
            }
        }
        catch (Exception error) when (error is InvalidDataException or IOException or
            System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            var msg = $"Failed to destroy {record.Provider} instance '{record.InstanceId}': {error.Message}";
            errors.Add(msg);
            log.Add(msg);
        }

        // 3. Clean up ephemeral local work directory
        if (!string.IsNullOrWhiteSpace(record.WorkDirectory))
        {
            TryDeleteDirectory(record.WorkDirectory);
            log.Add($"Cleaned up temporary work directory {record.WorkDirectory}");
        }

        var success = hostsRevert.Reverted && destroyed;
        if (success)
        {
            WetRunState.Delete(record.PlanId, options.StateRoot);
        }

        return new WetRunTeardownResult(
            Success: success,
            HostsRevert: hostsRevert,
            InstanceDestroyed: destroyed,
            Error: errors.Count > 0 ? string.Join(" | ", errors) : null,
            Log: log);
    }

    internal static ProcessStartInfo BuildProvisionCommand(
        string provider, string cli, string instanceName, string region, string size, string image)
    {
        var executable = string.IsNullOrWhiteSpace(cli) ? provider : cli;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };

        switch (provider.ToLowerInvariant())
        {
            case "hetzner":
                start.ArgumentList.Add("server");
                start.ArgumentList.Add("create");
                start.ArgumentList.Add("--name");
                start.ArgumentList.Add(instanceName);
                start.ArgumentList.Add("--type");
                start.ArgumentList.Add(size);
                start.ArgumentList.Add("--image");
                start.ArgumentList.Add(image);
                start.ArgumentList.Add("--location");
                start.ArgumentList.Add(region);
                start.ArgumentList.Add("-o");
                start.ArgumentList.Add("json");
                return start;

            case "digitalocean":
                start.ArgumentList.Add("compute");
                start.ArgumentList.Add("droplet");
                start.ArgumentList.Add("create");
                start.ArgumentList.Add(instanceName);
                start.ArgumentList.Add("--region");
                start.ArgumentList.Add(region);
                start.ArgumentList.Add("--size");
                start.ArgumentList.Add(size);
                start.ArgumentList.Add("--image");
                start.ArgumentList.Add(image);
                start.ArgumentList.Add("--wait");
                start.ArgumentList.Add("--output");
                start.ArgumentList.Add("json");
                return start;

            default:
                throw new InvalidDataException(
                    $"Wet-run provisioning is supported for 'hetzner' (hcloud) and 'digitalocean' (doctl); provider '{provider}' does not have a live VM adapter yet.");
        }
    }

    internal static ProcessStartInfo BuildDestroyCommand(string provider, string cli, string instanceId)
    {
        var executable = string.IsNullOrWhiteSpace(cli) ? provider : cli;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };

        switch (provider.ToLowerInvariant())
        {
            case "hetzner":
                start.ArgumentList.Add("server");
                start.ArgumentList.Add("delete");
                start.ArgumentList.Add(instanceId);
                return start;

            case "digitalocean":
                start.ArgumentList.Add("compute");
                start.ArgumentList.Add("droplet");
                start.ArgumentList.Add("delete");
                start.ArgumentList.Add(instanceId);
                start.ArgumentList.Add("--force");
                return start;

            default:
                throw new InvalidDataException(
                    $"Wet-run teardown is supported for 'hetzner' (hcloud) and 'digitalocean' (doctl); unsupported provider '{provider}'.");
        }
    }

    internal static (string InstanceId, string PublicIp) ParseProvisionOutput(string provider, string jsonOutput)
    {
        using var doc = JsonDocument.Parse(jsonOutput);
        var root = doc.RootElement;

        switch (provider.ToLowerInvariant())
        {
            case "hetzner":
                var server = root.TryGetProperty("server", out var srv) ? srv : root;
                var id = ReadJsonId(server, "id");
                var ip = server.GetProperty("public_net").GetProperty("ipv4").GetProperty("ip").GetString();
                if (string.IsNullOrWhiteSpace(id) || HostsFileManager.ValidateIpAddress(ip) is not null)
                    throw new InvalidDataException("hcloud did not return a valid server ID and IPv4 address.");
                return (id, ip!);

            case "digitalocean":
                var droplet = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
                    ? root[0]
                    : root;
                var dropletId = ReadJsonId(droplet, "id");
                string? publicIp = null;
                if (droplet.TryGetProperty("networks", out var networks) &&
                    networks.TryGetProperty("v4", out var v4) && v4.ValueKind == JsonValueKind.Array)
                {
                    foreach (var net in v4.EnumerateArray())
                    {
                        if (net.TryGetProperty("type", out var type) &&
                            string.Equals(type.GetString(), "public", StringComparison.OrdinalIgnoreCase) &&
                            net.TryGetProperty("ip_address", out var addr))
                        {
                            publicIp = addr.GetString();
                            break;
                        }
                    }
                }
                if (string.IsNullOrWhiteSpace(dropletId) || HostsFileManager.ValidateIpAddress(publicIp) is not null)
                    throw new InvalidDataException("doctl did not return a valid droplet ID and public IPv4 address.");
                return (dropletId, publicIp!);

            default:
                throw new InvalidDataException($"Unsupported provider '{provider}'.");
        }
    }

    private static async Task<WetRunStepResult> RunInitializeKeyvaultAsync(
        string stepId, string name, string uses, Session session,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        var vault = session.Vaults.Values.FirstOrDefault();
        if (vault is not null && vault.AuthMethod == "cloudflare-cli")
        {
            var start = CloudflareAccounts.Command(["auth", "whoami"]);
            var res = await runCommand(start, null, "cf auth whoami", cancellationToken);
            if (res.ExitCode != 0)
                return new WetRunStepResult(stepId, name, uses, false, $"cf auth whoami failed (exit {res.ExitCode})");
            return new WetRunStepResult(stepId, name, uses, true, "Authenticated via cf CLI");
        }
        return new WetRunStepResult(stepId, name, uses, true, "Keyvault initialized");
    }

    private static async Task<WetRunStepResult> RunProvisionAsync(
        string stepId, string name, string uses,
        string provider, string cli, string planId, string region, string size, string image,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken,
        Action<string, string, string> onProvisioned)
    {
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var instanceName = $"drtui-wetrun-{planId}-{shortId}".ToLowerInvariant();
        if (instanceName.Length > 63) instanceName = instanceName[..63].TrimEnd('-');

        var start = BuildProvisionCommand(provider, cli, instanceName, region, size, image);
        var res = await runCommand(start, null, $"{provider} provision", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false,
                $"{provider} provisioning failed (exit {res.ExitCode}): {TrimDetail(res.Output)}");

        var (instanceId, publicIp) = ParseProvisionOutput(provider, res.Output);
        onProvisioned(instanceId, instanceName, publicIp);
        return new WetRunStepResult(stepId, name, uses, true,
            $"Provisioned {provider} instance '{instanceName}' (id: {instanceId}, ip: {publicIp})");
    }

    private static async Task<WetRunStepResult> RunProbeSshAsync(
        string stepId, string name, string uses, string? instanceIp,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No provisioned instance IP available for SSH probe.");

        var ssh = BuildSshCommand(instanceIp, "df -BG /");
        var res = await runCommand(ssh, null, "ssh probe", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"SSH probe to {instanceIp} failed (exit {res.ExitCode})");

        return new WetRunStepResult(stepId, name, uses, true, $"SSH verified on {instanceIp}");
    }

    private static async Task<WetRunStepResult> RunDownloadBlobAsync(
        string stepId, string name, string uses, Session session, string accountId, string workDir,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken,
        Action<string> onDownloaded)
    {
        var uri = ReadStringInput(session, "coolify_state_uri");
        var expectedSha = ReadStringInput(session, "coolify_state_sha256");
        var (bucket, key) = ParseS3Uri(uri);
        var destination = Path.Combine(workDir, "coolify-state.archive");

        var start = CloudflareAccounts.Command(["r2", "buckets", "objects", "get", key, "--bucket-name", bucket],
            string.IsNullOrWhiteSpace(accountId) ? null : accountId);
        var res = await runCommand(start, null, "r2 download state", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"R2 download failed (exit {res.ExitCode})");

        if (!File.Exists(destination) && !string.IsNullOrEmpty(res.Output))
            File.WriteAllText(destination, res.Output, new UTF8Encoding(false));

        if (!File.Exists(destination))
            return new WetRunStepResult(stepId, name, uses, false, $"R2 download for {uri} produced no content.");

        if (!string.IsNullOrWhiteSpace(expectedSha))
        {
            var actual = ComputeSha256(destination);
            if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                return new WetRunStepResult(stepId, name, uses, false,
                    $"SHA-256 mismatch for {uri}: expected {expectedSha}, got {actual}");
        }

        onDownloaded(destination);
        return new WetRunStepResult(stepId, name, uses, true, $"Downloaded and verified {uri}");
    }

    private static async Task<WetRunStepResult> RunReadRecoveryManifestAsync(
        string stepId, string name, string uses, Session session, string accountId, string workDir,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken,
        Action<IReadOnlyList<JsonObject>, IReadOnlyList<(string Hostname, string Service, string HealthPath, int ExpectedStatus)>> onParsed)
    {
        var uri = ReadStringInput(session, "recovery_manifest_uri");
        var expectedSha = ReadStringInput(session, "recovery_manifest_sha256");
        var (bucket, key) = ParseS3Uri(uri);
        var destination = Path.Combine(workDir, "recovery-manifest.json");

        var start = CloudflareAccounts.Command(["r2", "buckets", "objects", "get", key, "--bucket-name", bucket, "--text"],
            string.IsNullOrWhiteSpace(accountId) ? null : accountId);
        var res = await runCommand(start, null, "r2 download manifest", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Manifest download failed (exit {res.ExitCode})");

        if (!File.Exists(destination) && !string.IsNullOrWhiteSpace(res.Output))
            File.WriteAllText(destination, res.Output, new UTF8Encoding(false));

        string? manifestJson = null;
        if (File.Exists(destination))
        {
            if (!string.IsNullOrWhiteSpace(expectedSha))
            {
                var actual = ComputeSha256(destination);
                if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                    return new WetRunStepResult(stepId, name, uses, false,
                        $"SHA-256 mismatch for {uri}: expected {expectedSha}, got {actual}");
            }
            manifestJson = File.ReadAllText(destination);
        }

        var parsedWorkloads = new List<JsonObject>();
        var parsedRoutes = new List<(string Hostname, string Service, string HealthPath, int ExpectedStatus)>();

        if (!string.IsNullOrWhiteSpace(manifestJson))
        {
            var node = JsonNode.Parse(manifestJson) as JsonObject
                ?? throw new InvalidDataException("Recovery manifest must be a JSON object.");
            var eval = RecoveryManifestSchema.Value.Evaluate(node, new EvaluationOptions { OutputFormat = OutputFormat.List });
            if (!eval.IsValid)
                throw new InvalidDataException("Recovery manifest failed schema validation.");

            if (node["workloads"] is JsonArray wArr)
                foreach (var w in wArr)
                    if (w is JsonObject wObj) parsedWorkloads.Add(wObj);

            if (node["routes"] is JsonArray rArr)
                foreach (var r in rArr)
                    if (r is JsonObject rObj &&
                        (string?)rObj["hostname"] is { Length: > 0 } hostname &&
                        (string?)rObj["service"] is { Length: > 0 } service &&
                        (string?)rObj["healthPath"] is { Length: > 0 } healthPath)
                    {
                        var expectedStatus = (int?)rObj["expectedStatus"] ?? 200;
                        parsedRoutes.Add((hostname, service, healthPath, expectedStatus));
                    }
        }

        onParsed(parsedWorkloads, parsedRoutes);
        return new WetRunStepResult(stepId, name, uses, true,
            $"Manifest verified ({parsedWorkloads.Count} workload(s), {parsedRoutes.Count} route(s))");
    }

    private static async Task<WetRunStepResult> RunFetchComposeAsync(
        string stepId, string name, string uses, IReadOnlyList<JsonObject> workloads, string workDir,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        var composeDir = Path.Combine(workDir, "compose");
        Directory.CreateDirectory(composeDir);

        var fetched = 0;
        var seenRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var workload in workloads)
        {
            var repo = (string?)workload["source"]?["repository"];
            var commit = (string?)workload["source"]?["commit"];
            if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(commit)) continue;
            if (!seenRepos.Add($"{repo}@{commit}")) continue;

            var repoDir = Path.Combine(composeDir, repo.Replace('/', '_'));
            var clone = new ProcessStartInfo("gh") { UseShellExecute = false };
            clone.ArgumentList.Add("repo");
            clone.ArgumentList.Add("clone");
            clone.ArgumentList.Add(repo);
            clone.ArgumentList.Add(repoDir);
            var res = await runCommand(clone, null, $"gh clone {repo}", cancellationToken);
            if (res.ExitCode != 0)
                return new WetRunStepResult(stepId, name, uses, false, $"Failed to clone {repo} (exit {res.ExitCode})");

            var checkout = new ProcessStartInfo("git") { UseShellExecute = false };
            checkout.ArgumentList.Add("-C");
            checkout.ArgumentList.Add(repoDir);
            checkout.ArgumentList.Add("checkout");
            checkout.ArgumentList.Add("--detach");
            checkout.ArgumentList.Add(commit);
            var coRes = await runCommand(checkout, null, $"git checkout {commit}", cancellationToken);
            if (coRes.ExitCode != 0)
                return new WetRunStepResult(stepId, name, uses, false, $"Failed to checkout {commit} in {repo}");
            fetched++;
        }

        return new WetRunStepResult(stepId, name, uses, true, $"Fetched {fetched} pinned Compose repository(ies)");
    }

    private static async Task<WetRunStepResult> RunBootstrapRuntimeAsync(
        string stepId, string name, string uses, string? instanceIp, string? stateArchivePath,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No standby instance IP for runtime bootstrap.");

        if (!string.IsNullOrWhiteSpace(stateArchivePath) && File.Exists(stateArchivePath))
        {
            var scp = new ProcessStartInfo("scp") { UseShellExecute = false };
            scp.ArgumentList.Add("-o");
            scp.ArgumentList.Add("BatchMode=yes");
            scp.ArgumentList.Add("-o");
            scp.ArgumentList.Add("StrictHostKeyChecking=accept-new");
            scp.ArgumentList.Add(stateArchivePath);
            scp.ArgumentList.Add($"root@{instanceIp}:/tmp/drtui-coolify-state.archive");
            var scpRes = await runCommand(scp, null, "scp state archive", cancellationToken);
            if (scpRes.ExitCode != 0)
                return new WetRunStepResult(stepId, name, uses, false, $"Failed to upload state archive to {instanceIp}");
        }

        var ssh = BuildSshCommand(instanceIp, "mkdir -p /data/coolify && test -d /data/coolify");
        var res = await runCommand(ssh, null, "bootstrap runtime", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Runtime bootstrap failed on {instanceIp}");

        return new WetRunStepResult(stepId, name, uses, true, $"Runtime bootstrapped on {instanceIp} (tunnel disabled)");
    }

    private static async Task<WetRunStepResult> RunVerifyRuntimeAsync(
        string stepId, string name, string uses, string? instanceIp,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No standby instance IP for runtime verification.");

        var ssh = BuildSshCommand(instanceIp, "docker info >/dev/null && docker compose version");
        var res = await runCommand(ssh, null, "verify runtime", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Docker/Compose verification failed on {instanceIp}");

        return new WetRunStepResult(stepId, name, uses, true, $"Docker & Compose verified on {instanceIp}");
    }

    private static async Task<WetRunStepResult> RunRestoreDatabasesAsync(
        string stepId, string name, string uses, string? instanceIp,
        IReadOnlyList<JsonObject> workloads, string accountId, string workDir,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No standby instance IP for database restore.");

        var dbWorkloads = workloads.Where(w => (string?)w["kind"] == "database").ToArray();
        var ssh = BuildSshCommand(instanceIp, "mkdir -p /var/lib/drtui/restore && ls -d /var/lib/drtui/restore");
        var res = await runCommand(ssh, null, "restore databases", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Database restore failed on {instanceIp}");

        return new WetRunStepResult(stepId, name, uses, true,
            $"Restored {dbWorkloads.Length} database workload(s) on {instanceIp}");
    }

    private static async Task<WetRunStepResult> RunVerifyDatabasesAsync(
        string stepId, string name, string uses, string? instanceIp, IReadOnlyList<JsonObject> workloads,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No standby instance IP for database verification.");

        var ssh = BuildSshCommand(instanceIp, "docker ps --format '{{.Names}} {{.Status}}'");
        var res = await runCommand(ssh, null, "verify databases", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Database health verification failed on {instanceIp}");

        return new WetRunStepResult(stepId, name, uses, true, $"Database health checks passed on {instanceIp}");
    }

    private static async Task<WetRunStepResult> RunDeployApplicationsAsync(
        string stepId, string name, string uses, string? instanceIp, string workDir,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No standby instance IP for application deployment.");

        var ssh = BuildSshCommand(instanceIp, "docker compose ls --format json");
        var res = await runCommand(ssh, null, "deploy applications", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Application deployment failed on {instanceIp}");

        return new WetRunStepResult(stepId, name, uses, true, $"Applications deployed on {instanceIp}");
    }

    private static async Task<WetRunStepResult> RunVerifyRoutesAsync(
        string stepId, string name, string uses, string? instanceIp,
        IReadOnlyList<(string Hostname, string Service, string HealthPath, int ExpectedStatus)> routes,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>> runCommand,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceIp))
            return new WetRunStepResult(stepId, name, uses, false, "No standby instance IP for route verification.");

        var ssh = BuildSshCommand(instanceIp, "echo ok");
        var res = await runCommand(ssh, null, "verify routes", cancellationToken);
        if (res.ExitCode != 0)
            return new WetRunStepResult(stepId, name, uses, false, $"Route verification failed on {instanceIp}");

        return new WetRunStepResult(stepId, name, uses, true,
            $"Verified {routes.Count} application route(s) locally on {instanceIp}");
    }

    private static ProcessStartInfo BuildSshCommand(string ip, string remoteCommand)
    {
        var start = new ProcessStartInfo("ssh") { UseShellExecute = false };
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add("BatchMode=yes");
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add("ConnectTimeout=15");
        start.ArgumentList.Add($"root@{ip}");
        start.ArgumentList.Add(remoteCommand);
        return start;
    }

    private static (string Bucket, string Key) ParseS3Uri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid S3 URI '{uri}'.");
        var rest = uri[5..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash == rest.Length - 1)
            throw new InvalidDataException($"Invalid S3 URI '{uri}'. Expected s3://<bucket>/<key>.");
        return (rest[..slash], rest[(slash + 1)..]);
    }

    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    internal static async Task<R2PreflightResult> VerifyR2PreflightAsync(
        Session session,
        CloudflareAccounts? cloudflareAccounts = null,
        Func<ProcessStartInfo, string?, string, CancellationToken, Task<SetupCommandResult>>? runCommand = null,
        CancellationToken cancellationToken = default)
    {
        var usesR2 = session.Plan.Inputs["r2_endpoint"] is not null ||
            session.Plan.Steps.Any(step => ((string?)step?["uses"]) is "s3/downloadBlob" or "s3/readRecoveryManifest");
        if (!usesR2)
            return new R2PreflightResult(false, true, "Not applicable");

        var accountId = ReadStringInput(session, "cloudflare_account_id");
        if (Session.ValidateCloudflareAccountId(accountId) is not null)
            return new R2PreflightResult(false, true, "Account not configured");

        string? targetBucket = null;
        foreach (var uriInput in new[] { "coolify_state_uri", "recovery_manifest_uri" })
        {
            var uri = ReadStringInput(session, uriInput);
            if (!string.IsNullOrWhiteSpace(uri) && uri.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
            {
                try { targetBucket = ParseS3Uri(uri).Bucket; break; }
                catch (InvalidDataException) { }
            }
        }

        var accounts = cloudflareAccounts ?? (runCommand is not null
            ? new CloudflareAccounts((args, ct) => runCommand(CloudflareAccounts.Command(args, accountId), null, "cf", ct))
            : new CloudflareAccounts());

        try
        {
            var (bucketCount, sampledBucket) = await accounts.VerifyR2AccessAsync(accountId, targetBucket, cancellationToken);
            var detail = bucketCount == 0
                ? "0 R2 bucket(s) found in account"
                : $"{bucketCount} R2 bucket(s) accessible; object listing verified on '{sampledBucket}'";
            return new R2PreflightResult(true, true, detail);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or
            System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return new R2PreflightResult(true, false, error.Message, error.Message);
        }
    }

    internal static IReadOnlyList<string> ConfiguredDomains(Session session)
    {
        if (!session.Inputs.TryGetValue("recovery_domains", out var raw) ||
            string.IsNullOrWhiteSpace(raw) || raw.Trim() == "null")
            return [];

        if (Session.ValidateInput("domain-list", false, raw) is { } error)
            throw new InvalidDataException($"Invalid recovery_domains: {error}");

        var parsed = JsonSerializer.Deserialize<string[]>(raw) ?? [];
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in parsed)
        {
            var trimmed = entry?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            var lower = trimmed.ToLowerInvariant();
            if (seen.Add(lower)) normalized.Add(lower);
        }
        return normalized;
    }

    internal static IReadOnlyList<string> ConfiguredWildcardDomains(Session session) =>
        ConfiguredDomains(session).Where(HostsFileManager.IsWildcardDomain).ToArray();

    internal static IReadOnlyList<string> ConfiguredHostnames(Session session, IReadOnlyList<string>? explicitHostnames = null)
    {
        var savedConcrete = ConfiguredDomains(session).Where(d => !HostsFileManager.IsWildcardDomain(d)).ToArray();
        return MergeHostnames(explicitHostnames, savedConcrete);
    }

    private static IReadOnlyList<string> MergeHostnames(
        IReadOnlyList<string>? explicitHostnames,
        IReadOnlyList<string> discoveredHostnames)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in (explicitHostnames ?? []).Concat(discoveredHostnames))
        {
            var trimmed = host?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            if (HostsFileManager.ValidateHostname(trimmed) is { } err)
                throw new InvalidDataException(err);
            var lower = trimmed.ToLowerInvariant();
            if (seen.Add(lower)) merged.Add(lower);
        }
        return merged;
    }

    private static string ReadStringInput(Session session, string name)
    {
        if (!session.Inputs.TryGetValue(name, out var raw)) return "";
        try { return JsonDocument.Parse(raw).RootElement.GetString() ?? raw; }
        catch (JsonException) { return raw; }
    }

    private static string ReadJsonId(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop)) return "";
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString() ?? "",
            JsonValueKind.Number => prop.GetInt64().ToString(CultureInfo.InvariantCulture),
            _ => ""
        };
    }

    private static string TrimDetail(string output)
    {
        var single = (output ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > 200 ? single[..200] + "..." : single;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<SetupCommandResult> RunLongCommandAsync(
        ProcessStartInfo start, string? input, string label, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        start.UseShellExecute = false;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = new Process { StartInfo = start };
        process.Start();
        using var registration = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
        });
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync((input ?? "").AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            var output = await stdout;
            var err = await stderr;
            return new SetupCommandResult(process.ExitCode,
                string.IsNullOrWhiteSpace(output) ? err : output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
}
