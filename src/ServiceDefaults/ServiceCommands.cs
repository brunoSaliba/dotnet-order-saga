using JasperFx;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace OrderSaga.ServiceDefaults;

public static class ServiceCommands
{
    /// <summary>
    /// Sem argumentos, inicia o serviço. <c>prepare</c> cria tabelas, filas e exchanges e termina; é o único
    /// momento em que o processo usa credenciais com permissão de criação. Os demais comandos são os da
    /// linha de comando do Wolverine, como <c>codegen write</c>.
    /// </summary>
    public static async Task<int> RunServiceAsync<TContext>(this WebApplication app, string[] args)
        where TContext : DbContext
    {
        switch (args)
        {
            case []:
            case [['-', '-', ..], ..]:
                await app.RunAsync();
                // Diferente de zero se o ListenerWatchdog encerrou o serviço.
                return Environment.ExitCode;
            case ["prepare"]:
                await app.PrepareAsync<TContext>();
                return 0;
            default:
                return await app.RunJasperFxCommands(args);
        }
    }

    private static async Task PrepareAsync<TContext>(this WebApplication app)
        where TContext : DbContext
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TContext>().Database.MigrateAsync();
        }

        await app.SetupResources();
    }
}
