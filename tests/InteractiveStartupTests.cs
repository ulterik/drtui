using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drtui;
using Spectre.Console;
using Xunit;

namespace Drtui.Tests;

[CollectionDefinition("Interactive startup", DisableParallelization = true)]
public class InteractiveStartupCollection;

[Collection("Interactive startup")]
public class InteractiveStartupTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task StartupEntersSetupWithoutAnOptInAndCanReturnToConfiguration(
        bool startWithSetup, bool missingConfiguration)
    {
        var document = JsonNode.Parse("""
            {
              "metadata":{"id":"startup","name":"Interactive startup","version":"1.0.0"},
              "inputs":{"setting":{"type":"string","required":true,"default":"configured"}},
              "providers":{"storage":{"kind":"storage","requiredClis":[]}},
              "steps":[]
            }
            """)!.AsObject();
        document["metadata"]!["id"] = "startup-" + Guid.NewGuid().ToString("N");
        if (missingConfiguration) document["inputs"]!["setting"]!.AsObject().Remove("default");
        var session = new Session(new Plan(document));
        var keys = new List<ConsoleKey>();
        if (startWithSetup || missingConfiguration)
        {
            if (missingConfiguration)
                keys.AddRange([ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter]);
            keys.AddRange(Enumerable.Repeat(ConsoleKey.DownArrow, 5));
            keys.Add(ConsoleKey.Enter);
        }
        keys.Add(ConsoleKey.Escape);

        using var writer = new StringWriter();
        var inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(writer)
        });
        inner.Profile.Width = 80;
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = inner;
        var input = new ScriptedInput(keys);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            await PlanConfiguration.OpenAsync(session, startWithSetup: startWithSetup);
        }
        finally { AnsiConsole.Console = previous; }

        var output = writer.ToString();
        Assert.Equal(startWithSetup || missingConfiguration, output.Contains("Pilot-light setup", StringComparison.Ordinal));
        Assert.DoesNotContain("Start guided setup?", output);
        Assert.DoesNotContain("Check CLI authentication?", output);
        Assert.Contains("Live recovery unavailable", output);
        Assert.Equal(0, input.Remaining);
    }

    [Fact]
    public void DefaultPlanChoiceAdvertisesSetupInsteadOfRequiringKnowledgeOfTheSettingsScreen()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var preview = PlanPreview.Load(Path.Combine(root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml"));
        using var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(writer) });
        console.Profile.Width = 80;
        console.Write(PlanPicker.Render([preview], 0, 80, startWithSetup: true));
        Assert.Contains("Choose a plan to set up", writer.ToString());
        Assert.Contains("Enter start setup", writer.ToString());
        Assert.DoesNotContain("Enter configure", writer.ToString());
        Assert.All(writer.ToString().Split('\n'), line => Assert.True(line.TrimEnd('\r').Length <= 80));
    }

    [Fact]
    public void ProviderPromptIncludesCloudflareAndAcceptsItsSelectionWithTheCfCli()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {
              "metadata":{"id":"cloudflare-choice"},
              "providers":{"hosting":{"kind":"infrastructure","config":{"provisioning":"native-cli"}}},
              "steps":[{"uses":"engine/probeSSH"}]
            }
            """)!.AsObject()));
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(writer)
        });
        var input = new ScriptedInput([ConsoleKey.Enter]);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            PlanSetupWizard.ConfigureHosting(session, "hosting");
        }
        finally { AnsiConsole.Console = previous; }
        Assert.Contains("Standby hosting provider:", writer.ToString());
        Assert.Contains("Cloudflare (Containers / Sandbox)", writer.ToString());
        Assert.Equal("cloudflare", (string?)session.Plan.Providers["hosting"]?["config"]?["provider"]);
        Assert.Equal("cf", (string?)session.Plan.Providers["hosting"]?["config"]?["clientPath"]);
        Assert.Equal(0, input.Remaining);
    }

    [Theory]
    [InlineData(0, "owner/current")]
    [InlineData(1, "org/backup")]
    [InlineData(2, PlanSetupWizard.NewRepositoryChoice)]
    [InlineData(3, null)]
    public void GitHubRepositoryChoiceUsesDiscoveredNamesWithoutTextEntry(int downPresses, string? expected)
    {
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(writer)
        });
        scripted.Inner.Profile.Width = 100;
        var input = new ScriptedInput(Enumerable.Repeat(ConsoleKey.DownArrow, downPresses).Append(ConsoleKey.Enter));
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            var selected = PlanSetupWizard.SelectRepository(new GitHubRepositoryDiscovery(
                ["owner/current", "org/backup"], "owner/current", null, null));
            Assert.Equal(expected, selected);
        }
        finally { AnsiConsole.Console = previous; }
        Assert.Contains("discovered by gh", writer.ToString());
        Assert.Contains("owner/current (current repository)", writer.ToString());
        Assert.DoesNotContain("Existing private GitHub repository (owner/repo):", writer.ToString());
        Assert.Equal(0, input.Remaining);
    }

    [Fact]
    public void NoWritablePrivateRepositoriesKeepsTheDraftWithoutRequestingTextInput()
    {
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        var input = new ScriptedInput([ConsoleKey.DownArrow, ConsoleKey.Enter]);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            Assert.Null(PlanSetupWizard.SelectRepository(new GitHubRepositoryDiscovery([], null, null, null)));
        }
        finally { AnsiConsole.Console = previous; }
        Assert.Contains("no writable private repositories", writer.ToString());
        Assert.Contains(PlanSetupWizard.NewRepositoryChoice, writer.ToString());
        Assert.Equal(0, input.Remaining);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NewRepositoryFlowDiscoversPersonalAndOrganizationOwnersAndRequiresCreationConfirmation(
        bool existingRepositories, bool useOrganization)
    {
        var requests = new List<IReadOnlyList<string>>();
        var owner = useOrganization ? "my-org" : "my-user";
        var storage = new GitHubPlanStorage((arguments, _, _) =>
        {
            requests.Add(arguments);
            return Task.FromResult(new SetupCommandResult(0, requests.Count switch
            {
                1 => "my-user",
                2 => """{"login":"my-org"}""",
                3 => "https://github.com/" + owner + "/drtui-recovery-plans",
                4 => JsonSerializer.Serialize(new { nameWithOwner = owner + "/drtui-recovery-plans", isPrivate = true, viewerPermission = "ADMIN" }),
                _ => throw new InvalidOperationException("No upload should be attempted.")
            }));
        });
        var keys = new List<ConsoleKey>();
        if (existingRepositories) keys.Add(ConsoleKey.DownArrow);
        keys.Add(ConsoleKey.Enter);
        if (useOrganization) keys.Add(ConsoleKey.DownArrow);
        keys.AddRange([ConsoleKey.Enter, ConsoleKey.Enter, ConsoleKey.Y, ConsoleKey.Enter]);
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        scripted.Inner.Profile.Width = 120;
        var input = new ScriptedInput(keys);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            var repository = await PlanSetupWizard.ChooseRepositoryAsync(storage, new GitHubRepositoryDiscovery(
                existingRepositories ? ["owner/existing"] : [], null, null, null));
            Assert.Equal(owner + "/drtui-recovery-plans", repository);
        }
        finally { AnsiConsole.Console = previous; }
        Assert.Contains("my-user (your account)", writer.ToString());
        Assert.Contains("my-org (organization)", writer.ToString());
        Assert.Contains("Create private GitHub repository", writer.ToString());
        Assert.Contains("plan upload is a separate confirmation", writer.ToString());
        Assert.Equal(new[] { "repo", "create", owner + "/drtui-recovery-plans", "--private" }, requests[2]);
        Assert.Equal(4, requests.Count);
        Assert.Equal(0, input.Remaining);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackingOutOfOwnerSelectionOrDecliningCreationNeverCreatesARepository(bool backFromOwners)
    {
        var calls = 0;
        var storage = new GitHubPlanStorage((_, _, _) => Task.FromResult(new SetupCommandResult(0, ++calls switch
        {
            1 => "my-user",
            2 => """{"login":"my-org"}""",
            _ => throw new InvalidOperationException("No repository should be created.")
        })));
        var keys = new List<ConsoleKey> { ConsoleKey.Enter };
        keys.AddRange(backFromOwners
            ? [ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter]
            : new[] { ConsoleKey.Enter, ConsoleKey.Enter, ConsoleKey.Enter });
        keys.AddRange([ConsoleKey.DownArrow, ConsoleKey.Enter]);
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        var input = new ScriptedInput(keys);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            Assert.Null(await PlanSetupWizard.ChooseRepositoryAsync(storage, new GitHubRepositoryDiscovery([], null, null, null)));
        }
        finally { AnsiConsole.Console = previous; }
        Assert.Equal(2, calls);
        Assert.Equal(0, input.Remaining);
    }

    [Fact]
    public async Task CloudflareSetupShowsCommonMissingSettingsAndSeparatesImplementationBlockers()
    {
        var document = JsonNode.Parse("""
            {
              "metadata":{"id":"placeholder"},
              "inputs":{
                "backup_location":{"type":"string","required":true,"description":"Exact backup object"},
                "vm_flavor":{"type":"string","required":true}
              },
              "providers":{"hosting":{"kind":"infrastructure","requiredClis":["cf"],
                "config":{"provisioning":"native-cli","provider":"cloudflare","clientPath":"cf","targetKind":"cloudflare-container"}}},
              "steps":[
                {"uses":"hosting/provision","with":{"flavor":"${{ inputs.vm_flavor }}"}},
                {"uses":"engine/probeSSH"}
              ]
            }
            """)!.AsObject();
        document["metadata"]!["id"] = "cloudflare-setup-" + Guid.NewGuid().ToString("N");
        var session = new Session(new Plan(document));
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        scripted.Inner.Profile.Width = 120;
        var input = new ScriptedInput(new[] { ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter }
            .Concat(Enumerable.Repeat(ConsoleKey.DownArrow, 5)).Append(ConsoleKey.Enter));
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            Assert.Same(session, await PlanSetupWizard.OpenAsync(session, DrEnvironment.FromValue(null)));
        }
        finally { AnsiConsole.Console = previous; }
        var output = writer.ToString();
        Assert.Contains("backup_location:", output);
        Assert.Contains("required input is missing", output);
        Assert.Contains("Compatibility:", output);
        Assert.Contains("SSH host recovery", output);
        Assert.DoesNotContain("vm_flavor: required input is missing", output);
        Assert.DoesNotContain("Check CLI authentication?", output);
        Assert.Equal("cloudflare", (string?)session.Plan.Providers["hosting"]?["config"]?["provider"]);
        Assert.Equal(0, input.Remaining);
    }

    [Fact]
    public async Task CompletedLocalSetupReviewsImplementationStatusWithoutRestartingAuthenticationOrPublication()
    {
        var document = JsonNode.Parse("""
            {"metadata":{"id":"placeholder"},"inputs":{},"providers":{},"steps":[]}
            """)!.AsObject();
        document["metadata"]!["id"] = "completed-setup-" + Guid.NewGuid().ToString("N");
        var session = new Session(new Plan(document));
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        scripted.Inner.Profile.Width = 120;
        var input = new ScriptedInput(new[] { ConsoleKey.Enter, ConsoleKey.Enter }
            .Concat(Enumerable.Repeat(ConsoleKey.DownArrow, 5)).Append(ConsoleKey.Enter));
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            await PlanSetupWizard.OpenAsync(session, DrEnvironment.FromValue(null));
        }
        finally { AnsiConsole.Console = previous; }
        var output = writer.ToString();
        Assert.Contains("Pilot-light configuration is complete.", output);
        Assert.Contains("Review setup status", output);
        Assert.Contains("Setup complete.", output);
        Assert.DoesNotContain("Check CLI authentication?", output);
        Assert.DoesNotContain("Publish config to private GitHub repo?", output);
        Assert.Equal(0, input.Remaining);
    }

    [Theory]
    [InlineData(40, ConsoleKey.Enter)]
    [InlineData(80, ConsoleKey.Escape)]
    [InlineData(100, ConsoleKey.Q)]
    public void ManualInstallerGuidanceUsesOneStaticFooterWithoutRedrawingOverTheInstructions(int width, ConsoleKey exitKey)
    {
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        scripted.Inner.Profile.Width = width;
        var input = new ScriptedInput([ConsoleKey.DownArrow, exitKey]);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            CliInstaller.ShowManualGuidance("coolify");
        }
        finally { AnsiConsole.Console = previous; }
        var output = writer.ToString();
        const string footer = "Enter / Esc / Q: back to settings";
        Assert.Equal(1, output.Split(footer, StringSplitOptions.None).Length - 1);
        Assert.Contains("Coolify installation", output);
        Assert.True(output.IndexOf("Coolify installation", StringComparison.Ordinal) < output.IndexOf(footer, StringComparison.Ordinal));
        Assert.DoesNotContain("> Back to settings", output);
        Assert.Equal(0, input.Remaining);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CloudflareAccountPickerLogsInOnlyWhenNeededAndSavesTheChosenAccount(bool alreadyAuthenticated, bool vault)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var session = new Session(PlanLoader.Load(Path.Combine(root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml")));
        var setup = PlanSetup.From(session, session.Check(_ => true));
        var field = vault ? Assert.Single(setup.VaultSettings) : setup.Inputs.Single(item => item.Label == "cloudflare_account_id");
        Assert.True(PlanSetupWizard.IsCloudflareSelectionField(field));
        var selectedId = new string('b', 32);
        var events = new List<string>();
        var authenticated = alreadyAuthenticated;
        var accounts = new CloudflareAccounts((_, _) =>
        {
            events.Add("discover");
            return Task.FromResult(new SetupCommandResult(0, authenticated
                ? JsonSerializer.Serialize(new
                {
                    authenticated = true, tokenValid = true,
                    accounts = new[]
                    {
                        new { id = new string('a', 32), name = "[red]Same name[/]" },
                        new { id = selectedId, name = "[red]Same name[/]" }
                    }
                })
                : """{"authenticated":false}"""));
        });
        var keys = new List<ConsoleKey>();
        if (!alreadyAuthenticated) keys.Add(ConsoleKey.Enter);
        keys.AddRange([ConsoleKey.DownArrow, ConsoleKey.Enter]);
        var output = await RunCloudflarePromptAsync(keys, () => PlanSetupWizard.ConfigureCloudflareFieldAsync(
            session, field, DrEnvironment.FromValue(null), accounts, _ => true, tool =>
            {
                Assert.Equal("cf", tool);
                Assert.Null(field.RawValue is "" ? null : field.RawValue);
                events.Add("login");
                authenticated = true;
                return Task.CompletedTask;
            }));
        Assert.Equal(alreadyAuthenticated ? new[] { "discover" } : new[] { "discover", "login", "discover" }, events);
        Assert.Equal(selectedId, vault ? session.Vaults["recovery_secrets"].AccountId :
            JsonSerializer.Deserialize<string>(session.Inputs["cloudflare_account_id"]));
        Assert.Contains(selectedId, output);
        Assert.Contains("[red]Same name[/]", output);
        Assert.Contains("Selected Cloudflare account.", output);
        Assert.DoesNotContain("Value:", output);
        Assert.Null(session.Plan.Inputs["cloudflare_account_id"]?["default"]);
        Assert.Equal("", (string?)session.Plan.Providers["recovery_secrets"]?["config"]?["accountId"]);

        var draftRoot = Path.Combine(Path.GetTempPath(), "drtui-cloudflare-" + Guid.NewGuid().ToString("N"));
        string? path = null;
        try
        {
            path = PlanStorage.SaveDraft(session, draftRoot);
            var loaded = new Session(PlanLoader.Load(path));
            Assert.Equal(selectedId, vault ? loaded.Vaults["recovery_secrets"].AccountId :
                JsonSerializer.Deserialize<string>(loaded.Inputs["cloudflare_account_id"]));
        }
        finally
        {
            if (path is not null) File.Delete(path);
            if (Directory.Exists(draftRoot))
            {
                Directory.Delete(Path.Combine(draftRoot, "coolify-s3-cloudflare"));
                Directory.Delete(draftRoot);
            }
        }
    }

    [Fact]
    public async Task R2SetupSelectsAnExistingBucketAndBackupObjectFromTheCloudflareCli()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var session = new Session(PlanLoader.Load(Path.Combine(root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml")));
        var accountId = new string('a', 32);
        var calls = new List<string[]>();
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls.Add(arguments.ToArray());
            return Task.FromResult(arguments[0] switch
            {
                "auth" => new SetupCommandResult(0, JsonSerializer.Serialize(new
                {
                    authenticated = true, tokenValid = true,
                    accounts = new[] { new { id = accountId, name = "Recovery account" } }
                })),
                "r2" when arguments.Count > 2 && arguments[2] == "objects" => new SetupCommandResult(0,
                    """{"objects":[{"key":"recovery/coolify-state.tar.zst"}]}"""),
                "r2" when arguments[1] == "buckets" => new SetupCommandResult(0,
                    """{"buckets":[{"name":"coolify-backups"}]}"""),
                _ => throw new InvalidOperationException("Unexpected command.")
            });
        });
        var endpoint = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(field => field.Label == "r2_endpoint");
        var output = await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, endpoint, DrEnvironment.FromValue(null),
                accounts, _ => true));
        Assert.Equal($"https://{accountId}.r2.cloudflarestorage.com",
            JsonSerializer.Deserialize<string>(session.Inputs["r2_endpoint"]));
        Assert.Contains("coolify-backups", output);

        var stateUri = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(field => field.Label == "coolify_state_uri");
        await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, stateUri, DrEnvironment.FromValue(null),
                accounts, _ => true));
        Assert.Equal("s3://coolify-backups/recovery/coolify-state.tar.zst",
            JsonSerializer.Deserialize<string>(session.Inputs["coolify_state_uri"]));
        Assert.Equal(2, calls.Count(arguments => arguments.SequenceEqual(["r2", "buckets", "list"])));
        Assert.Contains(calls, arguments => arguments.SequenceEqual(
            ["r2", "buckets", "objects", "list", "--bucket-name", "coolify-backups"]));
    }

    [Fact]
    public async Task R2EndpointSetupCanCreateAndVerifyANewBucketAfterExplicitConfirmation()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var session = new Session(PlanLoader.Load(Path.Combine(root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml")));
        var accountId = new string('a', 32);
        var calls = new List<string[]>();
        var bucketLists = 0;
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls.Add(arguments.ToArray());
            return Task.FromResult(arguments[0] switch
            {
                "auth" => new SetupCommandResult(0, JsonSerializer.Serialize(new
                {
                    authenticated = true, tokenValid = true,
                    accounts = new[] { new { id = accountId, name = "Recovery account" } }
                })),
                "r2" when arguments[2] == "list" => new SetupCommandResult(0,
                    JsonSerializer.Serialize(++bucketLists == 1
                        ? Array.Empty<object>()
                        : new[] { new { name = "new-recovery-bucket" } })),
                "r2" when arguments[2] == "create" => new SetupCommandResult(0, ""),
                _ => throw new InvalidOperationException("Unexpected command.")
            });
        });
        var endpoint = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(field => field.Label == "r2_endpoint");
        var output = await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, endpoint, DrEnvironment.FromValue(null),
                accounts, _ => true, askNewR2BucketName: () => "new-recovery-bucket",
                confirmR2BucketCreation: name => name == "new-recovery-bucket"));

        Assert.Equal($"https://{accountId}.r2.cloudflarestorage.com",
            JsonSerializer.Deserialize<string>(session.Inputs["r2_endpoint"]));
        Assert.Contains("Create a new R2 bucket", output);
        Assert.Contains("Created R2 bucket 'new-recovery-bucket'", output);
        Assert.Contains(calls, arguments => arguments.SequenceEqual(
            ["r2", "buckets", "create", "--name", "new-recovery-bucket"]));
        Assert.Equal(2, bucketLists);
    }

    [Fact]
    public async Task R2EndpointSetupDoesNotCreateABucketWithoutConfirmation()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var session = new Session(PlanLoader.Load(Path.Combine(root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml")));
        var accountId = new string('a', 32);
        var calls = new List<string[]>();
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls.Add(arguments.ToArray());
            return Task.FromResult(arguments[0] == "auth"
                ? new SetupCommandResult(0, JsonSerializer.Serialize(new
                {
                    authenticated = true, tokenValid = true,
                    accounts = new[] { new { id = accountId, name = "Recovery account" } }
                }))
                : new SetupCommandResult(0, """{"buckets":[]}"""));
        });
        var endpoint = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(field => field.Label == "r2_endpoint");

        await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, endpoint, DrEnvironment.FromValue(null),
                accounts, _ => true, askNewR2BucketName: () => "new-recovery-bucket",
                confirmR2BucketCreation: _ => false));

        Assert.DoesNotContain(calls, arguments => arguments.Contains("create", StringComparer.Ordinal));
        Assert.DoesNotContain("r2_endpoint", session.Inputs.Keys);
    }

    [Theory]
    [InlineData("missing-cli")]
    [InlineData("declined-login")]
    [InlineData("command-failed")]
    [InlineData("malformed-response")]
    [InlineData("empty-accounts")]
    [InlineData("login-failed")]
    [InlineData("login-not-valid")]
    public async Task CloudflareDiscoveryProblemsOfferExplicitFallbackWithoutOverwritingExistingValues(string scenario)
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{"cloudflare_account_id":{"type":"string","required":true}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var existingId = new string('c', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(existingId);
        var field = Assert.Single(PlanSetup.From(session, session.Check(_ => true)).Inputs);
        var calls = 0;
        var logins = 0;
        var accounts = new CloudflareAccounts((_, _) =>
        {
            calls++;
            return Task.FromResult(scenario switch
            {
                "command-failed" => new SetupCommandResult(1, "private command output"),
                "malformed-response" => new SetupCommandResult(0, "private malformed output"),
                "empty-accounts" => new SetupCommandResult(0, """{"authenticated":true,"tokenValid":true,"accounts":[]}"""),
                _ => new SetupCommandResult(0, """{"authenticated":false}""")
            });
        });
        var keys = new List<ConsoleKey>();
        if (scenario == "declined-login") keys.AddRange([ConsoleKey.N, ConsoleKey.Enter]);
        if (scenario is "login-failed" or "login-not-valid") keys.Add(ConsoleKey.Enter);
        keys.AddRange([ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter]);
        var output = await RunCloudflarePromptAsync(keys, () => PlanSetupWizard.ConfigureCloudflareFieldAsync(
            session, field, DrEnvironment.FromValue(null), accounts, _ => scenario != "missing-cli", _ =>
            {
                logins++;
                if (scenario == "login-failed") throw new IOException("Browser login failed.");
                return Task.CompletedTask;
            }));
        Assert.Equal(JsonSerializer.Serialize(existingId), session.Inputs["cloudflare_account_id"]);
        Assert.Equal(scenario == "missing-cli" ? 0 : scenario == "login-not-valid" ? 2 : 1, calls);
        Assert.Equal(scenario is "login-failed" or "login-not-valid" ? 1 : 0, logins);
        Assert.Contains("Enter account ID manually", output);
        Assert.Contains("Retry CLI discovery", output);
        Assert.Contains(scenario switch
        {
            "missing-cli" => "not installed",
            "declined-login" => "missing or expired",
            "empty-accounts" => "no accessible accounts",
            _ => "Cloudflare account discovery failed"
        }, output);
        Assert.DoesNotContain("private command output", output);
        Assert.DoesNotContain("private malformed output", output);
    }

    [Fact]
    public async Task CloudflarePickerPrioritizesTheCurrentAccountAndCanRetryDiscovery()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{"cloudflare_account_id":{"type":"string","required":true}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var current = new string('b', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(current);
        var field = Assert.Single(PlanSetup.From(session, session.Check(_ => true)).Inputs);
        var calls = 0;
        var accounts = new CloudflareAccounts((_, _) => Task.FromResult(++calls == 1
            ? new SetupCommandResult(1, "")
            : new SetupCommandResult(0, JsonSerializer.Serialize(new
            {
                authenticated = true, tokenValid = true,
                accounts = new[]
                {
                    new { id = new string('a', 32), name = "A account" },
                    new { id = current, name = "B account" }
                }
            }))));
        await RunCloudflarePromptAsync([ConsoleKey.DownArrow, ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, DrEnvironment.FromValue(null),
                accounts, _ => true, _ => throw new InvalidOperationException("No login expected.")));
        Assert.Equal(2, calls);
        Assert.Equal(JsonSerializer.Serialize(current), session.Inputs["cloudflare_account_id"]);
    }

    [Fact]
    public async Task CloudflarePickerAllowsValidatedManualEntryWhenTheCliIsUnavailable()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{"cloudflare_account_id":{"type":"string","required":true,"pattern":"^[a-fA-F0-9]{32}$"}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var current = new string('a', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(current);
        var field = Assert.Single(PlanSetup.From(session, session.Check(_ => true)).Inputs);
        var output = await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, DrEnvironment.FromValue(null),
                toolExists: _ => false));
        Assert.Equal(JsonSerializer.Serialize(current), session.Inputs["cloudflare_account_id"]);
        Assert.Contains("Value:", output);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CloudflareZonePickerUsesRecoveryAccountLoginAndPersistsTheExplicitZoneSelection(
        bool alreadyAuthenticated, bool existingZone)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var session = new Session(PlanLoader.Load(Path.Combine(root, "examples", "coolify-s3-cloudflare", "plan.drp.yaml")));
        var accountId = new string('a', 32);
        var selectedZone = new string('b', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(accountId);
        session.Vaults["recovery_secrets"] = session.Vaults["recovery_secrets"] with { AccountId = new string('c', 32) };
        if (existingZone) session.Inputs["cloudflare_zone_id"] = JsonSerializer.Serialize(selectedZone);
        var field = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(item => item.Label == "cloudflare_zone_id");
        Assert.True(PlanSetupWizard.IsCloudflareSelectionField(field));
        var events = new List<string>();
        var authenticated = alreadyAuthenticated;
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            if (arguments[0] == "auth")
            {
                events.Add("identity");
                return Task.FromResult(new SetupCommandResult(0, authenticated
                    ? """{"authenticated":true,"tokenValid":true,"accounts":[]}"""
                    : """{"authenticated":false}"""));
            }
            events.Add("zones");
            Assert.Equal(new[] { "zones", "list", "--account-id", accountId, "--page", "1", "--per-page", "50" }, arguments);
            return Task.FromResult(new SetupCommandResult(0, JsonSerializer.Serialize(new[]
            {
                new { id = new string('d', 32), name = "a.example.com", account = new { id = accountId } },
                new { id = selectedZone, name = "b.example.com", account = new { id = accountId } }
            })));
        });
        var keys = new List<ConsoleKey>();
        if (!alreadyAuthenticated) keys.Add(ConsoleKey.Enter);
        if (!existingZone) keys.Add(ConsoleKey.DownArrow);
        keys.Add(ConsoleKey.Enter);
        var output = await RunCloudflarePromptAsync(keys, () => PlanSetupWizard.ConfigureCloudflareFieldAsync(
            session, field, DrEnvironment.FromValue(null), accounts, _ => true, tool =>
            {
                Assert.Equal("cf", tool);
                events.Add("login");
                authenticated = true;
                return Task.CompletedTask;
            }));
        Assert.Equal(alreadyAuthenticated ? new[] { "identity", "zones" } :
            new[] { "identity", "login", "identity", "zones" }, events);
        Assert.Equal(JsonSerializer.Serialize(selectedZone), session.Inputs["cloudflare_zone_id"]);
        Assert.Equal(JsonSerializer.Serialize(accountId), session.Inputs["cloudflare_account_id"]);
        Assert.Equal(new string('c', 32), session.Vaults["recovery_secrets"].AccountId);
        Assert.Null(session.Plan.Inputs["cloudflare_zone_id"]?["default"]);
        Assert.Contains("b.example.com", output);
        Assert.Contains("Selected Cloudflare zone.", output);
        Assert.DoesNotContain("Value:", output);
        var draftRoot = Path.Combine(Path.GetTempPath(), "drtui-zone-" + Guid.NewGuid().ToString("N"));
        string? path = null;
        try
        {
            path = PlanStorage.SaveDraft(session, draftRoot);
            var loaded = new Session(PlanLoader.Load(path));
            Assert.Equal(session.Inputs["cloudflare_zone_id"], loaded.Inputs["cloudflare_zone_id"]);
            Assert.Equal(session.Inputs["cloudflare_account_id"], loaded.Inputs["cloudflare_account_id"]);
        }
        finally
        {
            if (path is not null) File.Delete(path);
            if (Directory.Exists(draftRoot))
            {
                Directory.Delete(Path.Combine(draftRoot, "coolify-s3-cloudflare"));
                Directory.Delete(draftRoot);
            }
        }
    }

    [Theory]
    [InlineData("missing-cli")]
    [InlineData("missing-account")]
    [InlineData("invalid-account")]
    [InlineData("empty-zones")]
    [InlineData("zone-command-failed")]
    [InlineData("malformed-response")]
    [InlineData("wrong-account")]
    [InlineData("declined-login")]
    public async Task CloudflareZoneDiscoveryProblemsOfferFallbackAndNeverOverwriteTheCurrentZone(string scenario)
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{
                "cloudflare_account_id":{"type":"string","required":true},
                "cloudflare_zone_id":{"type":"string","required":true,"pattern":"^[a-fA-F0-9]{32}$"}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var current = new string('b', 32);
        var accountId = new string('a', 32);
        session.Inputs["cloudflare_zone_id"] = JsonSerializer.Serialize(current);
        if (scenario != "missing-account")
            session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(scenario == "invalid-account" ? "invalid" : accountId);
        var field = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(item => item.Label == "cloudflare_zone_id");
        var calls = 0;
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls++;
            if (arguments[0] == "auth")
                return Task.FromResult(new SetupCommandResult(0, scenario == "declined-login"
                    ? """{"authenticated":false}"""
                    : """{"authenticated":true,"tokenValid":true,"accounts":[]}"""));
            return Task.FromResult(scenario switch
            {
                "zone-command-failed" => new SetupCommandResult(1, "private command output"),
                "malformed-response" => new SetupCommandResult(0, "private malformed output"),
                "wrong-account" => new SetupCommandResult(0, JsonSerializer.Serialize(new[]
                {
                    new { id = current, name = "example.com", account = new { id = new string('c', 32) } }
                })),
                _ => new SetupCommandResult(0, "[]")
            });
        });
        var keys = new List<ConsoleKey>();
        if (scenario == "declined-login") keys.AddRange([ConsoleKey.N, ConsoleKey.Enter]);
        keys.AddRange([ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter]);
        var output = await RunCloudflarePromptAsync(keys, () => PlanSetupWizard.ConfigureCloudflareFieldAsync(
            session, field, DrEnvironment.FromValue(null), accounts, _ => scenario != "missing-cli",
            _ => throw new InvalidOperationException("No login expected.")));
        Assert.Equal(JsonSerializer.Serialize(current), session.Inputs["cloudflare_zone_id"]);
        Assert.Equal(scenario is "missing-cli" or "missing-account" or "invalid-account" ? 0 :
            scenario == "declined-login" ? 1 : 2, calls);
        Assert.Contains("Enter zone ID manually", output);
        Assert.Contains("Retry CLI discovery", output);
        Assert.Contains(scenario switch
        {
            "missing-cli" => "not installed",
            "missing-account" or "invalid-account" => "Choose a valid recovery Cloudflare account",
            "declined-login" => "missing or expired",
            "empty-zones" => "no accessible zones",
            _ => "Cloudflare zone discovery failed"
        }, output);
        Assert.DoesNotContain("private command output", output);
        Assert.DoesNotContain("private malformed output", output);
    }

    [Fact]
    public async Task CloudflareZonePickerCanRetryAfterFailureWithoutFallingBackToManualInput()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{
                "cloudflare_account_id":{"type":"string","required":true},
                "cloudflare_zone_id":{"type":"string","required":true}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(accountId);
        var field = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(item => item.Label == "cloudflare_zone_id");
        var calls = 0;
        var accounts = new CloudflareAccounts((arguments, _) =>
        {
            calls++;
            return Task.FromResult(arguments[0] == "auth"
                ? new SetupCommandResult(0, """{"authenticated":true,"tokenValid":true,"accounts":[]}""")
                : calls == 2 ? new SetupCommandResult(1, "") : new SetupCommandResult(0, JsonSerializer.Serialize(new[]
                {
                    new { id = zoneId, name = "example.com", account = new { id = accountId } }
                })));
        });
        var output = await RunCloudflarePromptAsync([ConsoleKey.DownArrow, ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, DrEnvironment.FromValue(null),
                accounts, _ => true, _ => throw new InvalidOperationException("No login expected.")));
        Assert.Equal(4, calls);
        Assert.Equal(JsonSerializer.Serialize(zoneId), session.Inputs["cloudflare_zone_id"]);
        Assert.DoesNotContain("Value:", output);
    }

    [Fact]
    public async Task CloudflareZonePickerAllowsManualEntryWhenTheCliIsUnavailable()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{"cloudflare_zone_id":{"type":"string","required":true,"pattern":"^[a-fA-F0-9]{32}$"}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var current = new string('a', 32);
        session.Inputs["cloudflare_zone_id"] = JsonSerializer.Serialize(current);
        var field = Assert.Single(PlanSetup.From(session, session.Check(_ => true)).Inputs);
        var output = await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, DrEnvironment.FromValue(null),
                toolExists: _ => false));
        Assert.Equal(JsonSerializer.Serialize(current), session.Inputs["cloudflare_zone_id"]);
        Assert.Contains("Value:", output);
    }

    [Fact]
    public async Task RecoveryDomainPickerSavesOnlySelectedNamesAndRetainsPreviouslySavedNames()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{
                "cloudflare_account_id":{"type":"string"},
                "cloudflare_zone_id":{"type":"string"},
                "recovery_domains":{"type":"domain-list","required":false}},
             "providers":{},"steps":[]}
            """)!.AsObject()));
        var accountId = new string('a', 32);
        var zoneId = new string('b', 32);
        session.Inputs["cloudflare_account_id"] = JsonSerializer.Serialize(accountId);
        session.Inputs["cloudflare_zone_id"] = JsonSerializer.Serialize(zoneId);
        session.Inputs["recovery_domains"] = """["legacy.example.com"]""";
        var field = PlanSetup.From(session, session.Check(_ => true)).Inputs.Single(item => item.Label == "recovery_domains");
        var accounts = new CloudflareAccounts((arguments, _) => Task.FromResult(new SetupCommandResult(0,
            arguments[0] switch
            {
                "auth" => """{"authenticated":true,"tokenValid":true,"accounts":[]}""",
                "zones" => JsonSerializer.Serialize(new[]
                {
                    new { id = zoneId, name = "example.com", account = new { id = accountId } }
                }),
                "dns" => JsonSerializer.Serialize(new[]
                {
                    new { id = "1".PadLeft(32, '0'), name = "app.example.com", type = "A" },
                    new { id = "2".PadLeft(32, '0'), name = "unused.example.com", type = "CNAME" }
                }),
                _ => throw new InvalidOperationException("Unexpected CLI command.")
            })));
        var output = await RunCloudflarePromptAsync([ConsoleKey.Enter, ConsoleKey.Spacebar, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, DrEnvironment.FromValue(null), accounts, _ => true));
        Assert.Equal(new[] { "app.example.com", "legacy.example.com" }, WetRunRunner.ConfiguredHostnames(session));
        var yaml = PlanStorage.Export(session);
        Assert.Contains("app.example.com", yaml);
        Assert.Contains("legacy.example.com", yaml);
        Assert.DoesNotContain("unused.example.com", yaml);
        Assert.Contains("Selected 2 recovery domain(s)", output);
    }

    [Fact]
    public async Task RecoveryDomainDiscoveryFailureLeavesTheSavedListUnchanged()
    {
        var session = new Session(new Plan(JsonNode.Parse("""
            {"inputs":{"recovery_domains":{"type":"domain-list"}},"providers":{},"steps":[]}
            """)!.AsObject()));
        session.Inputs["recovery_domains"] = """["app.example.com"]""";
        var field = Assert.Single(PlanSetup.From(session, session.Check(_ => true)).Inputs);
        var output = await RunCloudflarePromptAsync(
            [ConsoleKey.Enter, ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter],
            () => PlanSetupWizard.ConfigureCloudflareFieldAsync(session, field, DrEnvironment.FromValue(null), toolExists: _ => false));
        Assert.Equal("""["app.example.com"]""", session.Inputs["recovery_domains"]);
        Assert.Contains("domain discovery failed", output);
        Assert.Contains("No domain value was changed", output);
    }

    private static async Task<string> RunCloudflarePromptAsync(IEnumerable<ConsoleKey> keys, Func<Task> action)
    {
        using var writer = new StringWriter();
        var console = DispatchProxy.Create<IAnsiConsole, ScriptedConsole>();
        var scripted = (ScriptedConsole)console;
        scripted.Inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = new AnsiConsoleOutput(writer)
        });
        scripted.Inner.Profile.Width = 160;
        var input = new ScriptedInput(keys);
        scripted.Input = input;
        var previous = AnsiConsole.Console;
        try
        {
            AnsiConsole.Console = console;
            await action();
        }
        finally { AnsiConsole.Console = previous; }
        Assert.Equal(0, input.Remaining);
        return writer.ToString();
    }

    public class ScriptedConsole : DispatchProxy
    {
        public IAnsiConsole Inner { get; set; } = null!;
        public IAnsiConsoleInput Input { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Input" ? Input : targetMethod!.Invoke(Inner, args);
    }

    internal sealed class ScriptedInput(IEnumerable<ConsoleKey> keys) : IAnsiConsoleInput
    {
        private readonly Queue<ConsoleKey> pending = new(keys);
        internal int Remaining => pending.Count;
        public bool IsKeyAvailable() => false;

        public ConsoleKeyInfo? ReadKey(bool intercept)
        {
            if (!pending.TryDequeue(out var key))
                throw new InvalidOperationException("Startup requested unexpected additional input.");
            var character = key switch
            {
                ConsoleKey.Enter => '\r',
                ConsoleKey.Y => 'y',
                ConsoleKey.N => 'n',
                _ => '\0'
            };
            return new ConsoleKeyInfo(character, key, false, false, false);
        }

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ReadKey(intercept));
        }
    }
}
