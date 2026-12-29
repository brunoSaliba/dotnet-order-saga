using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderSaga.Contracts;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;

namespace OrderSaga.ServiceDefaults;

public static class MessagingExtensions
{
    private const string EnvelopeSchema = "wolverine";

    /// <summary>
    /// Liga o serviço ao RabbitMQ com outbox e inbox no PostgreSQL. Nada é criado em execução:
    /// filas, exchanges e tabelas vêm do comando <c>prepare</c>.
    /// </summary>
    /// <param name="builder">A aplicação do serviço.</param>
    /// <param name="service">A exchange e as filas do serviço.</param>
    /// <param name="configure">O que é só deste serviço: o destino de cada mensagem, com <see cref="Send{TMessage}"/>, e regras próprias.</param>
    public static WebApplicationBuilder AddServiceMessaging<TContext>(
        this WebApplicationBuilder builder, ServiceTopology service, Action<WolverineOptions> configure)
        where TContext : DbContext
    {
        builder.AddServiceDatabase<TContext>();
        builder.Services.AddHostedService<DeadLetterMetrics<TContext>>();
        builder.Services.AddHostedService<ListenerWatchdog>();
        builder.Services.AddHostedService<ScheduledMessagesStarter>();

        var connectionString = builder.Configuration.GetDatabaseConnectionString();
        var broker = builder.Configuration.GetRequiredSection("Messaging");

        builder.Host.UseWolverine(options =>
        {
            options.ServiceName = service.Name;
            options.ApplicationAssembly = typeof(TContext).Assembly;

            options.PersistMessagesWithPostgresql(connectionString, EnvelopeSchema);
            // Eager abre a transação antes do handler. Sem isso, um SQL direto seria gravado mesmo se o resto falhasse.
            options.UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Eager);
            options.Policies.AutoApplyTransactions();
            options.Policies.UseDurableInboxOnAllListeners();
            options.Policies.UseDurableOutboxOnAllSendingEndpoints();
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            // Se o serviço grava a mensagem mas não chega a enviá-la, ela é reenviada depois deste prazo (padrão: 1 hora).
            // Pode sair repetida, o que os consumidores aceitam.
            options.Durability.OutboxStaleTime = TimeSpan.FromMinutes(5);
            ScheduledMessagesStarter.DisableBuiltInPolling(options.Durability);
            options.Durability.DeadLetterQueueExpirationEnabled = true;
            options.Durability.DeadLetterQueueExpiration = TimeSpan.FromDays(broker.GetValue("DeadLetterRetentionDays", 30));

            var rabbit = options.UseRabbitMq(factory =>
                {
                    factory.HostName = broker["Host"]!;
                    factory.Port = broker.GetValue("Port", 5672);
                    factory.UserName = broker["Username"]!;
                    factory.Password = broker["Password"]!;
                })
                // O outbox apaga a mensagem depois do envio. Sem a confirmação do broker, que vem desligada por padrão,
                // uma queda nesse instante perderia a mensagem.
                .ConfigureChannelCreation(channel =>
                {
                    channel.PublisherConfirmationsEnabled = true;
                    channel.PublisherConfirmationTrackingEnabled = true;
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

            foreach (var queue in service.Queues)
            {
                options.ListenToRabbitQueue(queue).UseInterop(
                    (runtime, endpoint) => new ContractMessageMapper(new RabbitMqEnvelopeMapper(endpoint, runtime)));
            }

            // Vale a primeira regra que combina com o erro: as do serviço vêm antes das gerais.
            configure(options);
            options.AddFailurePolicies();
        });

        return builder;
    }

    /// <summary>Envia um tipo de mensagem pela exchange de quem publica até a fila de quem consome.</summary>
    public static void Send<TMessage>(this WolverineOptions options, ServiceTopology from, string to) =>
        options.PublishMessage<TMessage>().ToRabbitRoutingKey(from.Exchange, to);
}
