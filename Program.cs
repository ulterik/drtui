using Drtui;
using Spectre.Console;

try
{
    var argsList = Environment.GetCommandLineArgs().Skip(1).ToArray();
    var environment = DrEnvironment.FromValue(Environment.GetEnvironmentVariable("DR_ENV"));
    var first = argsList.FirstOrDefault();
    if (first == "drill")
    {
        var planArg = argsList.Length > 1 ? argsList[1] : null;
        return await GuidedDrTest.RunAsync(environment, planArg);
    }
    if (first is "init" or "status" or "backup" or "test" or "wet-run" or "teardown" or "failover" or "rollback" or "help" or "--help" or "-h")
    {
        var result = await PilotLightCli.RunAsync(argsList, environment);
        if (!string.IsNullOrEmpty(result.Output)) Console.WriteLine(result.Output);
        return result.ExitCode;
    }
    if (first == "command")
    {
        var result = DrCommandEngine.Execute(environment, string.Join(' ', argsList.Skip(1)));
        Console.WriteLine(result.Output);
        return result.ExitCode;
    }
    if (first == "shell")
    {
        DrCommandPrompt.Open(environment);
        return 0;
    }
    if (first == "setup")
    {
        if (argsList.Length != 2) throw new InvalidDataException("Usage: drtui setup <plan.drp.yaml>");
        await PlanSetupWizard.OpenAsync(new Session(PlanLoader.Load(argsList[1])), environment);
        return 0;
    }
    var checkOnly = first == "check";
    var explicitUi = first == "ui";
    var root = (checkOnly || explicitUi ? argsList.Skip(1) : argsList).FirstOrDefault() ?? "examples";
    if (argsList.Length == 0)
    {
        if (AnsiConsole.Profile.Capabilities.Interactive)
            return await GuidedDrTest.RunAsync(environment);
        Console.WriteLine(PilotLightCli.HelpText());
        return 0;
    }
    if (checkOnly)
    {
        var paths = PlanLoader.Discover(root);
        if (paths.Length == 0) throw new InvalidDataException($"No plan.drp.yaml files found in {root}");
        var blocked = false;
        foreach (var path in paths)
        {
            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(path)}[/]");
            var checks = await new Session(PlanLoader.Load(path)).TestAsync();
            ShowChecks(checks);
            blocked |= checks.Any(check => check.Error is not null);
        }
        return blocked ? 1 : 0;
    }

    while (true)
    {
        var paths = PlanLoader.Discover(root);
        if (paths.Length == 0) throw new InvalidDataException($"No plan.drp.yaml files found in {root}");
        var startWithSetup = argsList.Length == 0;
        var selection = PlanPicker.Select(paths.Select(PlanPreview.Load).ToArray(), environment, startWithSetup);
        if (selection is null) break;
        try { await PlanConfiguration.OpenAsync(new Session(selection.Plan!), environment, startWithSetup); }
        catch (Exception error) when (error is InvalidDataException or IOException or YamlDotNet.Core.YamlException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or OperationCanceledException)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(error.Message)}[/]");
        }
    }
    return 0;
}
catch (Exception error) when (error is InvalidDataException or IOException or YamlDotNet.Core.YamlException)
{
    if (Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() == "command")
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { error = error.Message }));
    else AnsiConsole.MarkupLine($"[red]{Markup.Escape(error.Message)}[/]");
    return 1;
}

static void ShowChecks(IReadOnlyList<Check> checks)
{
    var table = new Table().AddColumn("Readiness").AddColumn("Status");
    foreach (var check in checks)
        table.AddRow(Markup.Escape(check.Label), check.Error is null
            ? "[green]OK[/]" : $"[red]BLOCKED: {Markup.Escape(check.Error)}[/]");
    AnsiConsole.Write(table);
}