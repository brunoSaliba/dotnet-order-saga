using System.Diagnostics;

namespace OrderSaga.IntegrationTests;

internal static class Eventually
{
    /// <summary>Espera uma condição que depende de mensagens. Falha no fim do limite, por padrão de 30 segundos.</summary>
    public static async Task TrueAsync(Func<Task<bool>> condition, Func<string> failure, TimeSpan? limit = null)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < (limit ?? TimeSpan.FromSeconds(30)), failure());
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
