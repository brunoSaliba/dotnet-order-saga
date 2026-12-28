using System.Diagnostics;
using System.Text;

namespace OrderSaga.ChaosRunner;

/// <summary>Roda o comando docker, a única ferramenta de que o teste depende nos dois ambientes.</summary>
internal static class Docker
{
    private static readonly Dictionary<string, string> NoSettings = [];

    /// <summary>A saída do comando, que precisa dar certo.</summary>
    public static async Task<string> OutputAsync(
        string[] arguments, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? settings = null)
    {
        var (exitCode, output, error) = await RunAsync(arguments, cancellationToken, settings);

        return exitCode == 0 ? output.Trim() : throw new ChaosException($"docker {string.Join(' ', arguments.Take(8))}: {error.Trim()}");
    }

    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string[] arguments, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? settings = null)
    {
        var start = new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var (name, value) in settings ?? NoSettings)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new ChaosException("o comando docker não iniciou.");
        // As duas saídas são lidas ao mesmo tempo: se uma enchesse, o processo pararia à espera de alguém a ler.
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);

            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            // Um comando ainda em curso concorreria com a limpeza. O que já roda dentro de um contêiner continua até o fim.
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }
}
