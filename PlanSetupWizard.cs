using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Spectre.Console;

namespace Drtui;

internal sealed record SetupTask(string Kind, string Label, string Guidance, SetupField? Field = null);

internal static class PlanSetupWizard
{
    internal const string NewRepositoryChoice = "Create a new private repository";

    internal static IReadOnlyList<SetupTask> Tasks(Session session, IReadOnlyList<Check> checks)
    {
        var setup = PlanSetup.From(session, checks);
        var tasks = new List<SetupTask>();
        var deferredInputs = HostingSetup.DeferredInputs(session.Plan);
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Label.StartsWith("hosting ", StringComparison.Ordinal) &&
            check.Error is not null).Select(check => new SetupTask("hosting", check.Label,
                "Choose a recovery compute provider. Cloudflare Containers/Sandbox and Linux/VPS providers use different recovery workflows.")));
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Label.StartsWith("CLI ", StringComparison.Ordinal) &&
            check.Error is not null).Select(check => new SetupTask("tool", check.Label,
                "Install only this plan's required tool. Every installer requires confirmation; no recovery resources are created.")));
        tasks.AddRange(setup.Inputs.Where(field => !deferredInputs.Contains(field.Label)).Concat(setup.VaultSettings)
            .Where(field => field.Error is not null)
            .Select(field => new SetupTask("field", field.Label, field.Description ?? "Configure this plan requirement.", field)));
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Label.StartsWith("Environment ", StringComparison.Ordinal) &&
            check.Error is not null).Select(check => new SetupTask("environment", check.Label,
                "Use a scoped bootstrap API token. Enter it masked for this process only, never into the plan or GitHub.")));
        tasks.AddRange(setup.LocalDependencies.Where(check => check.Error is not null &&
            !check.Label.StartsWith("hosting ", StringComparison.Ordinal) &&
            !check.Label.StartsWith("CLI ", StringComparison.Ordinal) &&
            !check.Label.StartsWith("target compatibility ", StringComparison.Ordinal) &&
            !check.Label.StartsWith("Environment ", StringComparison.Ordinal))
            .Select(check => new SetupTask("guidance", check.Label, check.Error!)));
        return tasks;
    }

    internal static void ShowStatus(Session session, IReadOnlyList<Check> checks, IReadOnlyList<SetupTask> tasks)
    {
        AnsiConsole.WriteLine($"{tasks.Count} local configuration items need attention. Remote access is not verified.");
        foreach (var task in tasks)
        {
            var reason = task.Field?.Error ?? checks.FirstOrDefault(check => check.Label == task.Label)?.Error ?? task.Guidance;
            AnsiConsole.MarkupLine($"[yellow]- {Markup.Escape(task.Label)}:[/] {Markup.Escape(reason)}");
        }
        var deferred = HostingSetup.DeferredInputs(session.Plan);
        if (deferred.Count > 0)
            AnsiConsole.WriteLine("Deferred until a compatible hosting workflow is available: " +
                string.Join(", ", deferred.Order(StringComparer.Ordinal)) + ". These inputs remain required by the current recovery plan.");
        var blockers = checks.Where(check => check.Error is not null &&
            (check.Label == "provider host" || check.Label.StartsWith("target compatibility ", StringComparison.Ordinal))).ToArray();
        if (blockers.Length > 0)
        {
            AnsiConsole.MarkupLine("[yellow]Implementation blockers (not missing configuration):[/]");
            foreach (var blocker in blockers)
                AnsiConsole.WriteLine($"{blocker.Label}: {blocker.Error}");
            AnsiConsole.WriteLine("Changing credentials or re-running configuration cannot implement these capabilities. You can still configure and save the applicable settings; live recovery remains unavailable.");
        }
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
        field.Label is "cloudflare_account_id" or "cloudflare_zone_id" ||
        field.Label.EndsWith(" / Cloudflare account ID", StringComparison.Ordinal);

    internal static async Task ConfigureCloudflareFieldAsync(Session session, SetupField field, DrEnvironment environment,
        CloudflareAccounts? accounts = null, Func<string, bool>? toolExists = null, Func<string, Task>? login = null)
    {
        accounts ??= new CloudflareAccounts();
        toolExists ??= Session.ToolExists;
        login ??= LoginAsync;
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
            AnsiConsole.WriteLine($"Cloudflare {resource} selected. Recovery permissions and secret access are not verified.");
            return;
        }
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
            session = new Session(saved);
        }
        var firstPass = true;
        while (true)
        {
            var checks = await session.TestAsync();
            var tasks = Tasks(session, checks);
            AnsiConsole.Clear();
            AnsiConsole.MarkupLine($"{environment.PromptMarkup} [bold aqua]Guided plan setup[/]");
            ShowStatus(session, checks, tasks);
            AnsiConsole.WriteLine("Recommended: private GitHub for the non-secret plan; Cloudflare Secrets Store for credentials.");
            AnsiConsole.WriteLine("Setup never provisions servers, changes DNS, or starts recovery.");

            var action = firstPass && tasks.Count > 0 ? "Configure missing requirements" :
                AnsiConsole.Prompt(new SelectionPrompt<string>().Title("Next setup action").AddChoices(
                    tasks.Count > 0 ? "Configure missing requirements" : "Local configuration complete (review status)",
                    "Review hosting selection", "Authentication and secret guidance",
                    "Save draft and publish to private GitHub", "Recheck local setup", "Back to configuration"));
            firstPass = false;
            if (action == "Back to configuration") return session;
            try
            {
                if (action is "Configure missing requirements" or "Local configuration complete (review status)")
                {
                    if (tasks.Count == 0)
                    {
                        AnsiConsole.WriteLine("No missing applicable local configuration. Save/publish the draft or return to configuration; implementation blockers are separate.");
                        Acknowledge();
                        continue;
                    }
                    var backToMenu = false;
                    foreach (var task in tasks)
                    {
                        AnsiConsole.MarkupLine($"[bold aqua]{Markup.Escape(task.Label)}[/]");
                        AnsiConsole.WriteLine(task.Guidance);
                        var choice = AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices(
                            "Configure now (recommended)", "Skip for now", "Back to setup menu"));
                        if (choice == "Back to setup menu")
                        {
                            backToMenu = true;
                            break;
                        }
                        if (choice == "Skip for now") continue;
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
                    if (AnsiConsole.Confirm("Review CLI authentication and recovery-secret setup?", true))
                        await AuthenticationAsync(session);
                    if (AnsiConsole.Confirm("Save and offer publication to your private GitHub repository?", true))
                        await PublishAsync(session);
                    Acknowledge();
                }
                else if (action == "Review hosting selection")
                {
                    foreach (var provider in HostingSetup.Providers(session.Plan).ToArray())
                        ConfigureHosting(session, provider.Key);
                    Save(session);
                }
                else if (action == "Authentication and secret guidance")
                    await AuthenticationAsync(session);
                else if (action == "Save draft and publish to private GitHub")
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
        var options = HostingSetup.Choices.Select(choice => choice.Name)
            .Concat(["Other Linux/VPS provider", "Leave unselected"]).ToArray();
        var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Which provider will host the recovered workloads?").AddChoices(options));
        if (selected == "Leave unselected") return;
        var choice = HostingSetup.Choices.FirstOrDefault(choice => choice.Name == selected);
        var provider = choice?.Provider ?? AnsiConsole.Ask<string>("Provider identifier (lowercase, no spaces):");
        var executable = choice?.Executable ?? AnsiConsole.Ask<string>("Provider's CLI executable (not a command):");
        HostingSetup.Configure(session.Plan.Providers[name]!, provider, executable);
        AnsiConsole.WriteLine(choice?.Documentation ?? "Follow your hosting provider's official CLI installation and authentication documentation.");
        if (choice?.TargetKind == "cloudflare-container")
        {
            AnsiConsole.WriteLine("Cloudflare selected with cf. Containers/Sandbox runs Linux microVM compute through Workers/Durable Objects, not the SSH host interface used by this plan.");
            if (HostingSetup.CompatibilityIssue(session.Plan, session.Plan.Providers[name]!) is { } compatibility)
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(compatibility)}[/]");
        }
        else AnsiConsole.WriteLine("Use a dedicated recovery project and scoped credentials. Select a region, size, and immutable image supported by this provider.");
        AnsiConsole.WriteLine("This saves a provider selection only. No server is provisioned; the execution adapter is still planned.");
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
        AnsiConsole.WriteLine("cf login does not set the bootstrap CLOUDFLARE_API_TOKEN required by this plan; guided setup accepts that token masked, for this process only.");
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
