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
    return await new Scenario(ComposeEnvironment.Find()).RunAsync(stop.Token) ? 0 : 1;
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
