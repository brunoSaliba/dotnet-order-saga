using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OrderSaga.Contracts;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace OrderSaga.ServiceDefaults;

public static class MessagingExtensions
{
    private const string EnvelopeSchema = "wolverine";

    /// <summary>
    /// Liga o serviço ao RabbitMQ com outbox e inbox no PostgreSQL. Nada é criado em execução:
    /// filas, exchanges e tabelas vêm do comando <c>prepare</c>.
    /// </summary>
    public static WebApplicationBuilder AddServiceMessaging<TContext>(this WebApplicationBuilder builder, ServiceTopology service)
        where TContext : DbContext
    {
        builder.AddServiceDatabase<TContext>();

        var connectionString = builder.Configuration.GetDatabaseConnectionString();
        var broker = builder.Configuration.GetRequiredSection("Messaging");

        builder.Host.UseWolverine(options =>
        {
            options.ServiceName = service.Name;
            options.ApplicationAssembly = typeof(TContext).Assembly;

            options.PersistMessagesWithPostgresql(connectionString, EnvelopeSchema);
            options.UseEntityFrameworkCoreTransactions();
            options.Policies.AutoApplyTransactions();
            options.Policies.UseDurableInboxOnAllListeners();
            options.Policies.UseDurableOutboxOnAllSendingEndpoints();
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;

            var rabbit = options.UseRabbitMq(factory =>
                {
                    factory.HostName = broker["Host"]!;
                    factory.Port = broker.GetValue("Port", 5672);
                    factory.UserName = broker["Username"]!;
                    factory.Password = broker["Password"]!;
                })
                // Mensagens mortas ficam no banco do serviço, onde podem ser consultadas e reprocessadas.
                .DisableDeadLetterQueueing()
                // O sistema não usa pergunta e resposta pelo broker, e o usuário do serviço não pode criar filas.
                .DisableSystemRequestReplyQueueDeclaration();

            foreach (var exchange in Topology.Services.Select(topology => topology.Exchange))
            {
                rabbit.DeclareExchange(exchange, declaration =>
                {
                    declaration.ExchangeType = ExchangeType.Direct;
                    foreach (var route in Topology.Routes.Where(route => route.Exchange == exchange))
                    {
                        declaration.BindQueue(route.Queue, route.Queue);
                    }
                });
            }

            options.ListenToRabbitQueue(service.Queue);
        });

        return builder;
    }
}
