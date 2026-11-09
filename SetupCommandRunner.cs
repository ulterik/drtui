using System.Diagnostics;
using System.Text;

namespace Drtui;

internal sealed record SetupCommandResult(int ExitCode, string Output);

internal static class SetupCommandRunner
{
    internal static async Task<SetupCommandResult> RunAsync(ProcessStartInfo start, string? input, string label,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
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
            var stdout = ReadBoundedAsync(process.StandardOutput, timeout, label);
            var stderr = ReadBoundedAsync(process.StandardError, timeout, label);
            await process.StandardInput.WriteAsync((input ?? "").AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            return new SetupCommandResult(process.ExitCode, await stdout);
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationTokenSource cancellation, string label)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation.Token)) > 0)
        {
            if (result.Length + count > 1024 * 1024)
            {
                cancellation.Cancel();
                throw new InvalidDataException($"{label} response exceeded the setup output limit.");
            }
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }
}
