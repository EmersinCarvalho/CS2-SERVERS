using System.Diagnostics;
using System.Text;

namespace CS2Servers.Core.Operations;

public interface IProcessRunner
{
    Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments,
        Action<string> output, CancellationToken token);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments,
        Action<string> output, CancellationToken token)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Não foi possível iniciar o processo.");
        var stdout = DrainAsync(process.StandardOutput, output);
        var stderr = DrainAsync(process.StandardError, output);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
            throw;
        }
        finally { await Task.WhenAll(stdout, stderr); }
        return process.ExitCode;
    }

    // Bound a line even if a child emits unlimited output without newlines.
    public static async Task DrainAsync(StreamReader reader, Action<string> receive)
    {
        char[] buffer = new char[2048];
        var line = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] is '\r' or '\n' || line.Length == 4096)
                {
                    if (line.Length > 0) receive(line.ToString());
                    line.Clear();
                }
                if (buffer[i] is not ('\r' or '\n')) line.Append(buffer[i]);
            }
        if (line.Length > 0) receive(line.ToString());
    }
}
