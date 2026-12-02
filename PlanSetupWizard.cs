using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Spectre.Console;

namespace Drtui;

internal sealed record SetupTask(string Kind, string Label, string Guidance, SetupField? Field = null);

internal static class PlanSetupWizard
{
    internal const string NewRepositoryChoice = "Create a new private repository";

    internal static IReadOnlyList<SetupTask> Tasks(Session session, IReadOnlyList<Check> checks, bool includeRecoveryInputs = false)
    {
        var setup = PlanSetup.From(session, checks);
        var tasks = new List<SetupTask>();
        var deferredInputs = HostingSetup.DeferredInputs(session.Plan);
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Label.StartsWith("hosting ", StringComparison.Ordinal) &&
            check.Error is not null).Select(check => new SetupTask("hosting", check.Label,
                "Choose a standby hosting provider for recovery.")));
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Label.StartsWith("CLI ", StringComparison.Ordinal) &&
            check.Error is not null).Select(check => new SetupTask("tool", check.Label,
                "Install the required CLI tool (requires confirmation).")));
        tasks.AddRange(setup.Inputs.Where(field => !deferredInputs.Contains(field.Label) &&
                (includeRecoveryInputs || !session.IsRecoveryInput(field.Label)))
            .OrderBy(field => field.Label switch
            {
                "cloudflare_account_id" => 0,
                "r2_endpoint" => 1,
                "cloudflare_zone_id" => 2,
                "coolify_state_uri" => 3,
                "recovery_manifest_uri" => 3,
                _ => 4
            }).Concat(setup.VaultSettings)
            .Where(field => field.Error is not null)
            .Select(field => new SetupTask("field", field.Label, FieldGuidance(field), field)));
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Label.StartsWith("Environment ", StringComparison.Ordinal) &&
            check.Error is not null).Select(check => new SetupTask("environment", check.Label,
                "Scoped API token for Secrets Store (masked, session only; not saved to plan).")));
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Error is not null &&
            !check.Label.StartsWith("hosting ", StringComparison.Ordinal) &&
            !check.Label.StartsWith("CLI ", StringComparison.Ordinal) &&
            !check.Label.StartsWith("target compatibility ", StringComparison.Ordinal) &&
            !check.Label.StartsWith("Environment ", StringComparison.Ordinal))
            .Select(check => new SetupTask("guidance", check.Label, check.Error!)));
        return tasks;
    }

    private static string FieldGuidance(SetupField field) => field.Label switch
    {
        "cloudflare_account_id" => "Select your Cloudflare account (also sets default R2 endpoint and Secrets Store account).",
        "r2_endpoint" => "Select an existing or new R2 bucket; endpoint is derived from the account.",
        "coolify_state_uri" or "recovery_manifest_uri" =>
            "Select the backup object in R2 (checksum verified against trusted inventory).",
        "recovery_domains" => "Discover DNS hostnames with cf and select the local wet-run mappings.",
        _ => field.Description ?? "Configure this setting."
    };

    internal static void ShowStatus(Session session, IReadOnlyList<Check> checks, IReadOnlyList<SetupTask> tasks)
    {
        if (tasks.Count == 0)
            AnsiConsole.MarkupLine("[green]Pilot-light configuration is complete.[/]");
        else
        {
            AnsiConsole.MarkupLine($"[yellow]{tasks.Count} setup item(s) remaining:[/]");
            foreach (var task in tasks)
            {
                var reason = task.Field?.Error ?? checks.FirstOrDefault(check => check.Label == task.Label)?.Error ?? task.Guidance;
                AnsiConsole.MarkupLine($"  [yellow]- {Markup.Escape(task.Label)}:[/] {Markup.Escape(reason)}");
            }
        }
        var recoveryInputs = session.Plan.Inputs
            .Where(item => Session.InputPhase(item.Value) == "recovery")
            .Select(item => item.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (recoveryInputs.Length > 0)
            AnsiConsole.MarkupLine($"[grey]Snapshot inputs ({Markup.Escape(string.Join(", ", recoveryInputs))}) are resolved at test/failover time.[/]");
        var blockers = checks.Where(check => check.Error is not null &&
            check.Label.StartsWith("target compatibility ", StringComparison.Ordinal)).ToArray();
        foreach (var blocker in blockers)
            AnsiConsole.MarkupLine($"[yellow]Compatibility:[/] {Markup.Escape(blocker.Error!)}");
    }

    internal static string? ValidateField(Session session, SetupField field, string entered)
    {
        if (session.Plan.Inputs[field.Label] is { } definition)
            return Session.ValidateInput(field.Type, field.Required, PlanConfiguration.Encode(field, entered),
                (string?)definition["pattern"]);
        if (field.Label.EndsWith(" / Cloudflare account ID", StringComparison.Ordinal))
            return Session.ValidateCloudflareAccountId(entered);
        return field.Required && string.IsNullOrWhiteSpace(entered) ? "required" : null;
    }

    internal static ProcessStartInfo LoginCommand(string tool)
    {
        string[] arguments = tool switch
        {
            "cf" => ["auth", "login"],
            "gh" => ["auth", "login", "--web", "--git-protocol", "https"],
            "hcloud" => ["context", "create", "drtui-recovery"],
            "doctl" => ["auth", "init"],
            _ => throw new InvalidOperationException("No verified automated login for this CLI; follow the vendor's instructions.")
        };
        if (tool == "cf") return CloudflareAccounts.Command(arguments);
        var command = new ProcessStartInfo(tool);
        command.UseShellExecute = false;
        foreach (var argument in arguments) command.ArgumentList.Add(argument);
        return command;
    }

    internal static bool IsCloudflareSelectionField(SetupField field) =>
        field.Label is "cloudflare_account_id" or "cloudflare_zone_id" or "recovery_domains" ||
        field.Label.EndsWith(" / Cloudflare account ID", StringComparison.Ordinal) ||
        field.Label is "r2_endpoint" or "coolify_state_uri" or "recovery_manifest_uri";

    internal static async Task ConfigureCloudflareFieldAsync(Session session, SetupField field, DrEnvironment environment,
        CloudflareAccounts? accounts = null, Func<string, bool>? toolExists = null, Func<string, Task>? login = null,
        Func<string>? askNewR2BucketName = null, Func<string, bool>? confirmR2BucketCreation = null)
    {
        accounts ??= new CloudflareAccounts();
        toolExists ??= Session.ToolExists;
        login ??= LoginAsync;
        if (field.Label == "recovery_domains")
        {
            await ConfigureRecoveryDomainsAsync(session, field, environment, accounts, toolExists, login);
            return;
        }
        if (field.Label is "r2_endpoint" or "coolify_state_uri" or "recovery_manifest_uri")
        {
            await ConfigureR2FieldAsync(session, field, environment, accounts, toolExists, login,
                askNewR2BucketName, confirmR2BucketCreation);
            return;
        }
        var isZone = field.Label == "cloudflare_zone_id";
        var resource = isZone ? "zone" : "account";
        var manual = $"Enter {resource} ID manually";
        const string skip = "Keep current value / skip for now";
        const string retry = "Retry CLI discovery";
        while (true)
        {
            IReadOnlyList<(string Id, string Name)> discovered = [];
            try
            {
                if (!toolExists("cf"))
                    AnsiConsole.WriteLine($"cf is not installed or not on PATH. Install it to sign in and discover your Cloudflare {resource}s.");
                else
                {
                    string? recoveryAccount = null;
                    if (isZone)
                    {
                        if (!session.Inputs.TryGetValue("cloudflare_account_id", out var rawAccount) ||
                            Session.ValidateInput("string", true, rawAccount) is not null ||
                            Session.ValidateCloudflareAccountId(recoveryAccount = JsonSerializer.Deserialize<string>(rawAccount)!) is not null)
                            throw new InvalidDataException("Choose a valid recovery Cloudflare account before discovering zones. The Secrets Store account is not used for DNS.");
                    }
                    var identity = await accounts.DiscoverAsync();
                    if (!identity.Authenticated)
                    {
                        AnsiConsole.WriteLine($"Cloudflare CLI credentials are missing or expired. Sign in before choosing a {resource}.");
                        if (AnsiConsole.Confirm("Start cf's browser login? Credentials stay outside the plan.", true))
                        {
                            await login("cf");
                            identity = await accounts.DiscoverAsync();
                            if (!identity.Authenticated)
                                throw new InvalidDataException("cf still does not report valid credentials after login.");
                        }
                    }
                    if (identity.Authenticated)
                    {
                        if (isZone)
                        {
                            AnsiConsole.WriteLine($"Discovering DNS zones in recovery account {recoveryAccount}.");
                            discovered = (await accounts.DiscoverZonesAsync(recoveryAccount!))
                                .Select(zone => (zone.Id, zone.Name)).ToArray();
                        }
                        else discovered = identity.Accounts.Select(account => (account.Id, account.Name)).ToArray();
                        if (discovered.Count == 0)
                            AnsiConsole.WriteLine($"cf returned no accessible {resource}s. Check account membership and permissions; no {resource} was selected.");
                    }
                }
            }
            catch (Exception error) when (error is InvalidDataException or IOException or Win32Exception or OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]Cloudflare {resource} discovery failed:[/] {Markup.Escape(error.Message)}");
                AnsiConsole.WriteLine($"No {resource} value was changed. Retry, enter the ID manually, or skip.");
            }
            var choices = discovered.OrderBy(account =>
                    !string.Equals(account.Id, field.DisplayValue, StringComparison.OrdinalIgnoreCase))
                .Select(account => $"{account.Name.ReplaceLineEndings(" ")} ({account.Id})").ToArray();
            var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title($"Cloudflare {resource} for [aqua]{Markup.Escape(field.Label)}[/]")
                .UseConverter(Markup.Escape)
                .AddChoices(choices.Concat([manual, retry, skip])));
            if (selected == retry) continue;
            if (selected == skip) return;
            if (selected == manual)
            {
                PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                return;
            }
            var selectedId = discovered.Single(account =>
                $"{account.Name.ReplaceLineEndings(" ")} ({account.Id})" == selected).Id;
            if (ValidateField(session, field, selectedId) is { } issue)
                throw new InvalidDataException($"The selected Cloudflare {resource} does not satisfy this plan: {issue}");
            field.Save(PlanConfiguration.Encode(field, selectedId));
            if (field.Label == "cloudflare_account_id")
                session.ApplyCloudflareAccountDefaults(selectedId);
            AnsiConsole.MarkupLine($"[green]Selected Cloudflare {resource}.[/]");
            return;
        }
    }

    private static async Task ConfigureRecoveryDomainsAsync(Session session, SetupField field, DrEnvironment environment,
        CloudflareAccounts accounts, Func<string, bool> toolExists, Func<string, Task> login)
    {
        const string discoverAll = "Discover DNS hostnames across all zones in account (cf)";
        const string discoverZone = "Discover DNS hostnames in selected zone only (cf)";
        const string manual = "Enter hostname JSON list manually";
        const string skip = "Keep current value / skip for now";
        AnsiConsole.WriteLine("Select recovery domains from A, AAAA, and CNAME records in your Cloudflare account (including wildcard domains like *.example.com).");
        AnsiConsole.WriteLine("Concrete hostnames map directly to the local hosts file during wet runs; wildcard domains require concrete subdomains (from the recovery manifest or --host) because OS hosts files do not support '*'.");
        while (true)
        {
            var action = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title("Recovery domains").AddChoices(discoverAll, discoverZone, manual, skip));
            if (action == skip) return;
            if (action == manual)
            {
                PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                return;
            }
            try
            {
                if (!toolExists("cf"))
                    throw new InvalidDataException("cf is not installed or not on PATH.");
                var accountId = ReadCloudflareInput(session, "cloudflare_account_id");
                var singleZone = action == discoverZone;
                var zoneId = singleZone ? ReadCloudflareInput(session, "cloudflare_zone_id") : null;
                var identity = await accounts.DiscoverAsync();
                if (!identity.Authenticated)
                {
                    if (!AnsiConsole.Confirm("Start cf's browser login? Credentials stay outside the plan.", true))
                        throw new InvalidDataException("Cloudflare login was skipped.");
                    await login("cf");
                    identity = await accounts.DiscoverAsync();
                    if (!identity.Authenticated)
                        throw new InvalidDataException("cf still does not report valid credentials after login.");
                }
                AnsiConsole.MarkupLine(singleZone
                    ? $"[grey]Discovering DNS records in zone {Markup.Escape(zoneId!)}...[/]"
                    : $"[grey]Discovering DNS records across all zones in account {Markup.Escape(accountId)}...[/]");
                var discovered = singleZone
                    ? await accounts.DiscoverDomainsAsync(accountId, zoneId!)
                    : await accounts.DiscoverAccountDomainsAsync(accountId);
                if (discovered.Count == 0)
                    throw new InvalidDataException(singleZone
                        ? "cf returned no eligible DNS hostnames in the selected zone."
                        : "cf returned no eligible DNS hostnames in your Cloudflare account.");
                var current = WetRunRunner.ConfiguredDomains(session);
                var choices = discovered.Concat(current).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                var prompt = new MultiSelectionPrompt<string>().Title($"Select domains for local wet-run testing ({choices.Length} found)")
                    .NotRequired().PageSize(15).UseConverter(Markup.Escape).AddChoices(choices);
                foreach (var hostname in current) prompt.Select(hostname);
                var selected = AnsiConsole.Prompt(prompt);
                field.Save(JsonSerializer.Serialize(selected));
                AnsiConsole.MarkupLine($"[green]Selected {selected.Count} recovery domain(s).[/]");
                var wildcards = selected.Where(HostsFileManager.IsWildcardDomain).ToArray();
                if (wildcards.Length > 0)
                {
                    AnsiConsole.MarkupLine(
                        $"[yellow]Note:[/] Wildcard domain(s) ({Markup.Escape(string.Join(", ", wildcards))}) are saved in the plan, " +
                        "but OS hosts files cannot resolve '*' directly — map concrete subdomains via the recovery manifest or --host during wet runs.");
                }
                return;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or Win32Exception or OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]Cloudflare domain discovery failed:[/] {Markup.Escape(error.Message)}");
                AnsiConsole.WriteLine("No domain value was changed. Retry discovery, enter the list manually, or skip.");
            }
        }
    }

    private static string ReadCloudflareInput(Session session, string name)
    {
        if (!session.Inputs.TryGetValue(name, out var raw) || Session.ValidateInput("string", true, raw) is not null)
            throw new InvalidDataException($"Configure {name} before discovering recovery domains.");
        var value = JsonSerializer.Deserialize<string>(raw)!;
        if (Session.ValidateCloudflareAccountId(value) is not null)
            throw new InvalidDataException($"Configure a valid {name} before discovering recovery domains.");
        return value;
    }

    private static async Task ConfigureR2FieldAsync(Session session, SetupField field, DrEnvironment environment,
        CloudflareAccounts accounts, Func<string, bool> toolExists, Func<string, Task> login,
        Func<string>? askNewR2BucketName, Func<string, bool>? confirmR2BucketCreation)
    {
        const string manual = "Enter value manually";
        const string retry = "Retry CLI discovery";
        const string skip = "Keep current value / skip for now";
        const string createBucket = "Create a new R2 bucket";
        var endpointField = field.Label == "r2_endpoint";
        askNewR2BucketName ??= () => AnsiConsole.Prompt(new TextPrompt<string>("New R2 bucket name:")
            .Validate(value => CloudflareAccounts.ValidateR2BucketName(value) is { } issue
                ? ValidationResult.Error(issue) : ValidationResult.Success()));
        if (!toolExists("cf"))
            AnsiConsole.WriteLine("cf is not installed or not on PATH. Install it to list your Cloudflare R2 buckets and objects.");
        if (!endpointField)
            AnsiConsole.WriteLine("Choose the exact existing backup object. Checksums remain a separate trusted-inventory requirement.");

        while (true)
        {
            try
            {
                if (!toolExists("cf"))
                    throw new InvalidDataException("cf is unavailable for R2 discovery.");
                var identity = await accounts.DiscoverAsync();
                if (!identity.Authenticated)
                {
                    AnsiConsole.WriteLine("Cloudflare CLI credentials are missing or expired. Sign in before listing R2 resources.");
                    if (!AnsiConsole.Confirm("Start cf's browser login? Credentials stay outside the plan.", true))
                        throw new InvalidDataException("Cloudflare login was skipped.");
                    await login("cf");
                    identity = await accounts.DiscoverAsync();
                    if (!identity.Authenticated)
                        throw new InvalidDataException("cf still does not report valid credentials after login.");
                }

                string accountId;
                if (endpointField)
                {
                    var currentAccount = R2AccountId(field.DisplayValue);
                    var accountChoice = SelectCloudflareAccount(identity.Accounts, currentAccount, manual, retry, skip);
                    if (accountChoice == retry) continue;
                    if (accountChoice == skip) return;
                    if (accountChoice == manual)
                    {
                        PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                        return;
                    }
                    accountId = identity.Accounts.Single(account =>
                        AccountLabel(account) == accountChoice).Id;
                }
                else
                {
                    accountId = R2AccountId(session.Inputs.TryGetValue("r2_endpoint", out var rawEndpoint)
                        ? JsonSerializer.Deserialize<string>(rawEndpoint) ?? "" : "") ??
                        throw new InvalidDataException("Choose the R2 account first by configuring r2_endpoint.");
                }

                var buckets = await accounts.DiscoverR2BucketsAsync(accountId);
                if (buckets.Count == 0 && !endpointField)
                    throw new InvalidDataException("cf returned no R2 buckets in this account. Check R2 access; no value was selected.");
                var bucketChoice = AnsiConsole.Prompt(new SelectionPrompt<string>()
                    .Title(endpointField ? "Choose an R2 bucket for this endpoint" : "Choose an existing R2 bucket")
                    .UseConverter(Markup.Escape)
                    .AddChoices(buckets.Select(bucket => "Bucket: " + bucket.Name)
                        .Concat(endpointField ? [createBucket] : [])
                        .Concat([manual, retry, skip])));
                if (bucketChoice == retry) continue;
                if (bucketChoice == skip) return;
                if (bucketChoice == createBucket)
                {
                    var newBucketName = askNewR2BucketName();
                    if (!(confirmR2BucketCreation?.Invoke(newBucketName) ??
                        AnsiConsole.Confirm($"Create R2 bucket '{Markup.Escape(newBucketName)}' in Cloudflare account {accountId}?", false)))
                        return;
                    var created = await accounts.CreateR2BucketAsync(accountId, newBucketName);
                    var endpoint = $"https://{accountId}.r2.cloudflarestorage.com";
                    if (ValidateField(session, field, endpoint) is { } createIssue)
                        throw new InvalidDataException($"The discovered R2 endpoint does not satisfy this plan: {createIssue}");
                    field.Save(PlanConfiguration.Encode(field, endpoint));
                    session.ApplyCloudflareAccountDefaults(accountId);
                    AnsiConsole.MarkupLine($"[green]Created R2 bucket '{Markup.Escape(created.Name)}'.[/]");
                    return;
                }
                if (bucketChoice == manual)
                {
                    PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                    return;
                }
                var bucketName = buckets.Single(bucket => "Bucket: " + bucket.Name == bucketChoice).Name;
                if (endpointField)
                {
                    var endpoint = $"https://{accountId}.r2.cloudflarestorage.com";
                    if (ValidateField(session, field, endpoint) is { } issue)
                        throw new InvalidDataException($"The discovered R2 endpoint does not satisfy this plan: {issue}");
                    field.Save(PlanConfiguration.Encode(field, endpoint));
                    session.ApplyCloudflareAccountDefaults(accountId);
                    AnsiConsole.MarkupLine($"[green]Selected R2 bucket '{Markup.Escape(bucketName)}'.[/]");
                    return;
                }

                var objects = await accounts.DiscoverR2ObjectsAsync(accountId, bucketName);
                if (objects.Count == 0)
                    throw new InvalidDataException($"R2 bucket '{bucketName}' contains no listable objects.");
                var objectChoice = AnsiConsole.Prompt(new SelectionPrompt<string>()
                    .Title("Choose the exact backup object")
                    .PageSize(12).EnableSearch()
                    .UseConverter(Markup.Escape)
                    .AddChoices(objects.Select(item => "Object: " + item.Key).Concat([manual, retry, skip])));
                if (objectChoice == retry) continue;
                if (objectChoice == skip) return;
                if (objectChoice == manual)
                {
                    PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                    return;
                }
                var key = objects.Single(item => "Object: " + item.Key == objectChoice).Key;
                var uri = $"s3://{bucketName}/{string.Join("/", key.Split('/').Select(Uri.EscapeDataString))}";
                if (ValidateField(session, field, uri) is { } uriIssue)
                    throw new InvalidDataException($"The discovered object URI does not satisfy this plan: {uriIssue}");
                field.Save(PlanConfiguration.Encode(field, uri));
                AnsiConsole.WriteLine("The selected object URI was saved. Its checksum must still come from the trusted backup inventory.");
                return;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or Win32Exception or
                OperationCanceledException or JsonException)
            {
                AnsiConsole.MarkupLine($"[red]Cloudflare R2 discovery failed:[/] {Markup.Escape(error.Message)}");
                AnsiConsole.WriteLine("No plan value was changed. If you chose bucket creation, check Cloudflare before retrying.");
                var action = AnsiConsole.Prompt(new SelectionPrompt<string>()
                    .AddChoices(manual, retry, skip));
                if (action == retry) continue;
                if (action == skip) return;
                PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                return;
            }
        }
    }

    private static string AccountLabel(CloudflareAccount account) =>
        $"{account.Name.ReplaceLineEndings(" ")} ({account.Id})";

    private static string SelectCloudflareAccount(IReadOnlyList<CloudflareAccount> accounts,
        string? preferredAccount, string manual, string retry, string skip)
    {
        var choices = accounts.OrderBy(account =>
                !string.Equals(account.Id, preferredAccount, StringComparison.OrdinalIgnoreCase))
            .ThenBy(account => account.Name, StringComparer.OrdinalIgnoreCase)
            .Select(AccountLabel).ToArray();
        return AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Choose the Cloudflare account that owns your R2 bucket")
            .UseConverter(Markup.Escape)
            .AddChoices(choices.Concat([manual, retry, skip])));
    }

    private static string? R2AccountId(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return null;
        const string suffix = ".r2.cloudflarestorage.com";
        var host = uri.Host;
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var accountId = host[..^suffix.Length];
        return Session.ValidateCloudflareAccountId(accountId) is null ? accountId : null;
    }

    internal static async Task<Session> OpenAsync(Session session, DrEnvironment environment)
    {
        if (!AnsiConsole.Profile.Capabilities.Interactive)
            throw new InvalidDataException("Guided setup requires an interactive terminal. Use check for non-interactive readiness.");
        var draft = PlanStorage.DraftPath(session);
        if (File.Exists(draft) && AnsiConsole.Confirm("Resume the saved local draft for this plan?", true))
        {
            var saved = PlanLoader.Load(draft);
            if ((string?)saved.Metadata["id"] != (string?)session.Plan.Metadata["id"])
                throw new InvalidDataException("Saved draft belongs to another plan.");
            PilotLightCli.SyncInputPhases(session.Plan, saved);
            session = new Session(saved);
        }
        var firstPass = true;
        while (true)
        {
            var checks = await session.TestAsync();
            var tasks = Tasks(session, checks);
            AnsiConsole.Clear();
            AnsiConsole.MarkupLine($"{environment.PromptMarkup} [bold aqua]Pilot-light setup[/]");
            ShowStatus(session, checks, tasks);

            var action = firstPass && tasks.Count > 0 ? "Configure missing requirements" :
                AnsiConsole.Prompt(new SelectionPrompt<string>().Title("Next action").AddChoices(new[]
                {
                    tasks.Count > 0 ? "Configure missing requirements" : "Review setup status",
                    "Hosting target", "CLI auth & secrets"
                }).AddChoices(session.Plan.Inputs["recovery_domains"] is not null ? ["Recovery domains"] : Array.Empty<string>())
                .AddChoices(
                    "Save & publish to GitHub", "Recheck", "Done"));
            firstPass = false;
            if (action == "Done") return session;
            try
            {
                if (action is "Configure missing requirements" or "Review setup status")
                {
                    if (tasks.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[green]Setup complete.[/] Next: run [aqua]drtui status[/] or [aqua]drtui test --dry-run[/].");
                        Acknowledge();
                        continue;
                    }
                    var backToMenu = false;
                    foreach (var task in tasks)
                    {
                        AnsiConsole.MarkupLine($"[bold aqua]{Markup.Escape(task.Label)}[/] [grey]- {Markup.Escape(task.Guidance)}[/]");
                        var choice = AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices(
                            "Configure", "Skip", "Back"));
                        if (choice == "Back")
                        {
                            backToMenu = true;
                            break;
                        }
                        if (choice == "Skip") continue;
                        if (task.Kind == "hosting")
                        {
                            ConfigureHosting(session, task.Label[8..]);
                            Save(session);
                            backToMenu = true;
                            break;
                        }
                        else if (task.Kind == "tool")
                            await CliInstaller.OpenAsync(checks.Where(check => check.Label == task.Label ||
                                check.Label.StartsWith("Environment ", StringComparison.Ordinal)).ToArray(), requiredOnly: true);
                        else if (task.Kind == "field")
                        {
                            var field = task.Field!;
                            if (IsCloudflareSelectionField(field))
                                await ConfigureCloudflareFieldAsync(session, field, environment);
                            else PlanConfiguration.Edit(field, environment, entered => ValidateField(session, field, entered));
                        }
                        else if (task.Kind == "environment")
                        {
                            var variable = task.Label[12..];
                            var token = AnsiConsole.Prompt(new TextPrompt<string>("Bootstrap token (masked, session only):").Secret());
                            Environment.SetEnvironmentVariable(variable, token, EnvironmentVariableTarget.Process);
                        }
                        else Acknowledge();
                        Save(session);
                    }
                    if (backToMenu) continue;
                    if (AnsiConsole.Confirm("Check CLI authentication?", false))
                        await AuthenticationAsync(session);
                    if (AnsiConsole.Confirm("Publish config to private GitHub repo?", false))
                        await PublishAsync(session);
                    Acknowledge();
                }
                else if (action == "Hosting target")
                {
                    foreach (var provider in HostingSetup.Providers(session.Plan).ToArray())
                        ConfigureHosting(session, provider.Key);
                    Save(session);
                }
                else if (action == "CLI auth & secrets")
                    await AuthenticationAsync(session);
                else if (action == "Recovery domains")
                {
                    var field = PlanSetup.From(session, checks).Inputs.Single(input => input.Label == "recovery_domains");
                    await ConfigureCloudflareFieldAsync(session, field, environment);
                    Save(session);
                }
                else if (action == "Save & publish to GitHub")
                    await PublishAsync(session);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
                Win32Exception or JsonException or OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]Setup action failed:[/] {Markup.Escape(error.Message)}");
                AnsiConsole.WriteLine("No success is assumed. Fix the requirement or skip it; recovery remains blocked.");
                Acknowledge();
            }
        }
    }

    internal static void ConfigureHosting(Session session, string name)
    {
        var choices = HostingSetup.Choices;
        var options = choices.Select(choice => choice.Name)
            .Concat(["Other Linux/VPS provider", "Leave unselected"]).ToArray();
        var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Standby hosting provider:").AddChoices(options));
        if (selected == "Leave unselected") return;
        var choice = choices.FirstOrDefault(choice => choice.Name == selected);
        var provider = choice?.Provider ?? AnsiConsole.Ask<string>("Provider identifier (lowercase, no spaces):");
        var executable = choice?.Executable ?? AnsiConsole.Ask<string>("Provider CLI executable:");
        HostingSetup.Configure(session.Plan.Providers[name]!, provider, executable);
        AnsiConsole.MarkupLine($"[green]Selected {Markup.Escape(provider)}[/] (CLI: [aqua]{Markup.Escape(executable)}[/]).");
    }

    private static async Task AuthenticationAsync(Session session)
    {
        var tools = session.Check().Where(check => check.Label.StartsWith("CLI ", StringComparison.Ordinal))
            .Select(check => check.Label[4..]).ToArray();
        foreach (var tool in tools)
        {
            if (!Session.ToolExists(tool)) { AnsiConsole.WriteLine($"{tool}: install the required CLI first."); continue; }
            if (tool == "cf" && (await new CloudflareAccounts().DiscoverAsync()).Authenticated)
            {
                AnsiConsole.WriteLine("cf: existing CLI login is valid. Recovery-provider access is not verified.");
                continue;
            }
            if (tool is "cf" or "gh" or "hcloud" or "doctl")
            {
                if (!AnsiConsole.Confirm($"Start {tool}'s interactive login? Vendor-managed credentials stay outside the plan.", false))
                    continue;
                await LoginAsync(tool);
            }
            else AnsiConsole.WriteLine($"{tool}: configure scoped authentication using the vendor's CLI; do not put tokens in plan inputs or shell command arguments.");
        }
        foreach (var requirement in PlanSetup.From(session, session.Check()).Secrets)
        {
            AnsiConsole.WriteLine($"Configure secret names in {requirement.Vault}: {string.Join(", ", requirement.Names)}");
            AnsiConsole.WriteLine("Use the provider's secure console. Secret existence and permissions are not checked by this local setup.");
        }
        if (session.Vaults.Values.Any(vault => vault.AuthMethod == "cloudflare-api-token"))
            AnsiConsole.WriteLine("This plan uses CLOUDFLARE_API_TOKEN for Secrets Store; enter it masked for this session only.");
        else if (session.Vaults.Values.Any(vault => vault.AuthMethod == "cloudflare-cli"))
            AnsiConsole.WriteLine("Cloudflare authentication uses your cf CLI login (no separate CLOUDFLARE_API_TOKEN required).");
        AnsiConsole.WriteLine("R2 credentials should be read-only for the backup bucket. DNS/Tunnel credentials should be scoped to the recovery account/zone.");
        Acknowledge();
    }

    private static void Save(Session session)
    {
        var path = PlanStorage.SaveDraft(session);
        AnsiConsole.WriteLine($"Saved a restricted, non-secret local draft: {path}");
    }

    private static async Task LoginAsync(string tool)
    {
        using var process = Process.Start(LoginCommand(tool)) ?? throw new IOException("Login process did not start.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException($"{tool} login exited with code {process.ExitCode}.");
        AnsiConsole.WriteLine($"{tool} login completed. This does not verify recovery-provider access.");
    }

    internal static string? SelectRepository(GitHubRepositoryDiscovery discovery)
    {
        if (discovery.Notice is not null) AnsiConsole.WriteLine(discovery.Notice);
        if (discovery.Repositories.Count == 0)
            AnsiConsole.WriteLine("gh found no writable private repositories. You can create one now or keep the local draft.");
        const string back = "Keep the local draft without uploading";
        var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Choose a private plan repository discovered by gh")
            .PageSize(10).EnableSearch()
            .UseConverter(name => Markup.Escape(name == discovery.PreferredRepository ? name + " (saved plan repository)" :
                string.Equals(name, discovery.CurrentRepository, StringComparison.OrdinalIgnoreCase) ? name + " (current repository)" : name))
            .AddChoices(discovery.Repositories.Concat([NewRepositoryChoice, back])));
        return selected == back ? null : selected;
    }

    internal static async Task<string?> ChooseRepositoryAsync(GitHubPlanStorage storage, GitHubRepositoryDiscovery discovery)
    {
        while (true)
        {
            var selected = SelectRepository(discovery);
            if (selected != NewRepositoryChoice) return selected;
            var owners = await storage.DiscoverOwnersAsync();
            const string back = "Back to repository selection";
            AnsiConsole.WriteLine("Choose your account or an organization. Organization policies and your token permissions may restrict private repository creation.");
            var login = AnsiConsole.Prompt(new SelectionPrompt<string>().Title("Who should own the new private repository?")
                .PageSize(10).EnableSearch()
                .UseConverter(value => Markup.Escape(value == back ? value :
                    value + (owners.First(owner => owner.Login == value).IsOrganization ? " (organization)" : " (your account)")))
                .AddChoices(owners.Select(owner => owner.Login).Concat([back])));
            if (login == back) continue;
            var name = AnsiConsole.Prompt(new TextPrompt<string>("New private repository name:")
                .DefaultValue("drtui-recovery-plans")
                .Validate(value => GitHubPlanStorage.ValidNewRepositoryName(value) ? ValidationResult.Success() :
                    ValidationResult.Error("Use 1-100 letters, digits, dots, hyphens, or underscores, not . or ..; enter a name, not owner/repo.")));
            AnsiConsole.WriteLine("This creates an empty private repository only. Local code is not pushed; plan upload is a separate confirmation.");
            if (!AnsiConsole.Confirm($"Create private GitHub repository {login}/{name}?", false)) continue;
            var repository = await storage.CreateRepositoryAsync(login, name);
            AnsiConsole.WriteLine($"GitHub confirmed the new private repository: {repository}");
            return repository;
        }
    }

    private static async Task PublishAsync(Session session)
    {
        Save(session);
        if (!Session.ToolExists("gh"))
        {
            AnsiConsole.WriteLine("GitHub CLI is needed to discover your private repositories.");
            await CliInstaller.OpenAsync([new Check("CLI gh", "not found on PATH")], requiredOnly: true);
            if (!Session.ToolExists("gh"))
            {
                AnsiConsole.WriteLine("GitHub CLI is still missing. The local draft remains saved; restart setup after gh is available on PATH.");
                Acknowledge();
                return;
            }
        }
        var storage = new GitHubPlanStorage();
        if (!await storage.IsAuthenticatedAsync())
        {
            AnsiConsole.WriteLine("gh authentication is unavailable. Sign in before discovering repositories.");
            if (!AnsiConsole.Confirm("Start GitHub's browser login now?", true))
            {
                Acknowledge();
                return;
            }
            await LoginAsync("gh");
            if (!await storage.IsAuthenticatedAsync())
                throw new InvalidDataException("gh authentication is still unavailable. Check GitHub access and retry; the local draft remains saved.");
        }
        var labels = session.Plan.Metadata["labels"] as System.Text.Json.Nodes.JsonObject;
        if (labels is null)
        {
            labels = new System.Text.Json.Nodes.JsonObject();
            session.Plan.Metadata["labels"] = labels;
        }
        var current = (string?)labels[PlanStorage.RepositoryLabel];
        var discovery = await storage.DiscoverRepositoriesAsync(current);
        var repository = await ChooseRepositoryAsync(storage, discovery);
        if (repository is null)
        {
            Acknowledge();
            return;
        }
        labels[PlanStorage.RepositoryLabel] = repository;
        Save(session);
        AnsiConsole.WriteLine($"Upload path: {repository}/plans/{session.Plan.Metadata["id"]}/plan.drp.yaml");
        AnsiConsole.WriteLine("Only non-secret plan values and secret references are saved. GitHub history retains uploaded versions.");
        if (AnsiConsole.Confirm("Verify the repository is private and create/update this plan file?", false))
        {
            await storage.PublishAsync(session, repository);
            AnsiConsole.WriteLine("GitHub confirmed the plan upload. Keep gh recovery access available independently of the failed host.");
        }
        Acknowledge();
    }

    private static void Acknowledge() =>
        AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices("Continue"));
}
