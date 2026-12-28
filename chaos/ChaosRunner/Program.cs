using System.Text;
using OrderSaga.ChaosRunner;

Console.OutputEncoding = Encoding.UTF8;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, pressed) =>
{
    // Sem isto o processo terminaria na hora, com um serviço parado e o prazo curto.
    pressed.Cancel = true;
    stop.Cancel();
};

try
{
    IEnvironment environment = args switch
    {
        [] => ComposeEnvironment.Find(),
        ["--kubernetes"] => new KubernetesEnvironment(),
        _ => throw new ChaosException("a única opção é --kubernetes. Sem ela, o teste usa o Docker Compose."),
    };

    return await new Scenario(environment).RunAsync(stop.Token) ? 0 : 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.WriteLine("Interrompido.");
    return 1;
}
catch (ChaosException error)
{
    Console.WriteLine($"FALHOU: {error.Message}");
    return 1;
}
