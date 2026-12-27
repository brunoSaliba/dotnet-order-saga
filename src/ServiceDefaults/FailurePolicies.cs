using JasperFx;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;

namespace OrderSaga.ServiceDefaults;

internal static class FailurePolicies
{
    private static readonly TimeSpan[] ShortWaits =
        [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];

    private static readonly TimeSpan[] LongWaits =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)];

    /// <summary>
    /// O que fazer quando um consumidor falha. Vale a primeira regra que combina com o erro. Quando as
    /// tentativas acabam, a mensagem vai para as mortas, no banco do serviço.
    /// </summary>
    public static void AddFailurePolicies(this WolverineOptions options)
    {
        options.OnException<InvalidMessageException>().MoveToErrorQueue();
        options.OnException<RequiredDataMissingException>().MoveToErrorQueue();

        // Outra mensagem do mesmo pedido gravou antes. Ler de novo e repetir resolve.
        options.OnException(IsConcurrencyConflict, "Conflito de versão").RetryWithCooldown(ShortWaits).WithFullJitter();

        // O banco pode levar minutos para voltar. A espera é agendada para não ocupar o consumidor.
        options.OnException(IsTemporaryDatabaseFailure, "Falha temporária do banco").ScheduleRetry(LongWaits);

        options.OnAnyException().RetryWithCooldown(ShortWaits);

        // O padrão do Wolverine para um tipo desconhecido é descartar, o que esconderia o problema.
        options.UnknownMessageBehavior = UnknownMessageBehavior.DeadLetterQueue;
    }

    private static bool IsConcurrencyConflict(Exception error) =>
        error is ConcurrencyException or DbUpdateConcurrencyException;

    // O EF embrulha o erro do Npgsql, então a causa pode estar alguns níveis abaixo.
    private static bool IsTemporaryDatabaseFailure(Exception? error) =>
        error is not null && (error is NpgsqlException { IsTransient: true } || IsTemporaryDatabaseFailure(error.InnerException));
}
