using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace OrderSaga.IntegrationTests;

/// <summary>Um serviço rodando como processo separado, igual ao contêiner, com a saída capturada.</summary>
internal sealed class ServiceProcess : IAsyncDisposable
{
    // Cada execução simultânea dos testes usa um bloco de 100 portas. O resto por 97 separa ids vizinhos.
    // Sem isso, no Windows, um serviço e um contêiner poderiam dividir a mesma porta sem erro.
    private static int _lastPort = 20_000 + (Environment.ProcessId % 97 * 100);

    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();

    private ServiceProcess(string service, IReadOnlyDictionary<string, string> settings, params string[] arguments)
    {
        var directory = OutputOf(service);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory,
        };
        start.ArgumentList.Add(Path.Combine(directory, $"OrderSaga.{service}.dll"));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in settings)
        {
            start.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = value;
        }

        Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{FreePort()}"), Timeout = TimeSpan.FromSeconds(15) };
        start.Environment["ASPNETCORE_URLS"] = Client.BaseAddress.ToString();
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";

        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += Capture;
        _process.ErrorDataReceived += Capture;
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public HttpClient Client { get; }

    public string Output => string.Join(Environment.NewLine, _output);

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    /// <returns>Se o processo terminou dentro do limite.</returns>
    public async Task<bool> WaitForExitAsync(TimeSpan limit)
    {
        for (var clock = Stopwatch.StartNew(); !HasExited && clock.Elapsed < limit;)
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        return HasExited;
    }

    public int OutputLines => _output.Count;

    /// <summary>Espera um texto na saída.</summary>
    /// <param name="after">Ignora as primeiras linhas, até este número.</param>
    /// <param name="orExit">Aceita também o fim do processo.</param>
    public Task WaitForOutputAsync(string text, int after = 0, bool orExit = false) => Eventually.TrueAsync(
        () => Task.FromResult((orExit && HasExited) || _output.Skip(after).Any(line => line.Contains(text, StringComparison.Ordinal))),
        () => $"O serviço não escreveu '{text}'.",
        TimeSpan.FromMinutes(2));

    /// <summary>Executa um comando do serviço até o fim e falha se ele falhar.</summary>
    public static async Task RunCommandAsync(string service, IReadOnlyDictionary<string, string> settings, params string[] command)
    {
        await using var process = new ServiceProcess(service, settings, command);
        await process._process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

        Assert.True(process._process.ExitCode == 0, $"{service} {string.Join(' ', command)} falhou:{Environment.NewLine}{process.Output}");
    }

    /// <summary>Inicia o serviço e espera ele responder em <c>/health/live</c>.</summary>
    public static async Task<ServiceProcess> StartAsync(string service, IReadOnlyDictionary<string, string> settings)
    {
        var process = new ServiceProcess(service, settings);
        for (var deadline = DateTime.UtcNow.AddSeconds(45); DateTime.UtcNow < deadline; await Task.Delay(200))
        {
            if (process._process.HasExited)
            {
                break;
            }

            try
            {
                if ((await process.Client.GetAsync("/health/live")).StatusCode == HttpStatusCode.OK)
                {
                    return process;
                }
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                // Ainda não abriu a porta ou não respondeu a tempo.
            }
        }

        // Só depois do fim do processo a saída capturada está completa.
        await process.StopAsync();
        var output = process.Output;
        await process.DisposeAsync();
        throw new InvalidOperationException($"{service} não iniciou:{Environment.NewLine}{output}");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _process.Dispose();
        Client.Dispose();
    }

    private async Task StopAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        await _process.WaitForExitAsync();
    }

    // A pasta do próprio serviço, e não a cópia na dos testes: a linha de comando do Wolverine carrega todas as DLLs da
    // pasta, e as do xUnit não abrem fora dos testes.
    private static string OutputOf(string service)
    {
        var tests = Repository.PathTo("tests", "IntegrationTests");

        return Path.Combine(Repository.PathTo("src", service), Path.GetRelativePath(tests, AppContext.BaseDirectory));
    }

    private void Capture(object sender, DataReceivedEventArgs line)
    {
        if (line.Data is not null)
        {
            _output.Enqueue(line.Data);
        }
    }

    /// <summary>
    /// Uma porta que nenhum outro teste recebe. Fica abaixo da faixa de onde o sistema e o Docker tiram as portas
    /// aleatórias; ali, outra conexão poderia pegá-la antes do uso ou enquanto um contêiner está parado.
    /// </summary>
    public static int FreePort()
    {
        while (true)
        {
            var port = Interlocked.Increment(ref _lastPort);
            try
            {
                using var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();

                return port;
            }
            catch (SocketException)
            {
                // Em uso por outro programa: tenta a próxima.
            }
        }
    }
}
