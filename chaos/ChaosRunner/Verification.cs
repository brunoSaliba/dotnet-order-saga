namespace OrderSaga.ChaosRunner;

/// <param name="OrderId">O pedido com o problema, se for de um só.</param>
public sealed record Problem(Guid? OrderId, string Description);

/// <summary>A troca de um serviço por uma revisão nova, com pedidos chegando.</summary>
public sealed record Update(string Service, int Accepted, int FailedAttempts, Shutdown Shutdown);

/// <summary>Confere a promessa do projeto comparando os bancos antes e depois das quedas. Critérios A12 e A13.</summary>
public static class Verification
{
    /// <summary>Metade do que o cluster espera antes de matar o processo.</summary>
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(30);

    /// <param name="accepted">Os pedidos que a API aceitou durante o teste.</param>
    /// <param name="acceptedWithoutBroker">Os que ela aceitou com o RabbitMQ fora do ar.</param>
    public static IReadOnlyList<Problem> FindProblems(
        Snapshot before, Snapshot after, IReadOnlySet<Guid> accepted, IReadOnlySet<Guid> acceptedWithoutBroker)
    {
        var problems = new List<Problem>();
        var earlier = before.Orders.Select(order => order.Id).ToHashSet();
        var orders = after.Orders.Where(order => !earlier.Contains(order.Id)).ToDictionary(order => order.Id);
        var reservations = after.Reservations.ToDictionary(reservation => reservation.OrderId);
        var ledger = after.Ledger.ToLookup(entry => entry.Key);

        problems.AddRange(accepted.Where(id => !orders.ContainsKey(id)).Select(id => new Problem(id, "foi aceito, mas não existe")));
        problems.AddRange(orders.Keys.Where(id => !accepted.Contains(id)).Select(id => new Problem(id, "existe, mas a API não o aceitou no teste")));

        foreach (var order in orders.Values)
        {
            var reserved = reservations.GetValueOrDefault(order.Id)?.Status == "Reserved";
            var entries = ledger[order.Id].ToList();
            problems.AddRange(ProblemsOf(order, reserved, entries).Select(description => new Problem(order.Id, description)));
        }

        // O gateway só impede duas cobranças com a mesma chave. Uma segunda, com outra chave, apareceria aqui.
        var earlierKeys = before.Ledger.Select(entry => entry.Key).ToHashSet();
        problems.AddRange(after.Ledger.Select(entry => entry.Key).Distinct()
            .Where(key => !earlierKeys.Contains(key) && !orders.ContainsKey(key))
            .Select(key => new Problem(key, "é a chave de uma cobrança que não pertence a nenhum pedido do teste")));

        // Se a mensagem se perdesse, o prazo cancelaria o pedido, e o resto pareceria certo.
        problems.AddRange(acceptedWithoutBroker
            .Where(id => reservations.GetValueOrDefault(id) is not ({ Items: > 0 } or { Status: "Rejected" }))
            .Select(id => new Problem(id, "foi aceito sem o RabbitMQ, e o estoque nunca decidiu a reserva")));

        problems.AddRange(StockProblems(before, after, orders));
        problems.AddRange(after.DeadMessages.Except(before.DeadMessages).Select(message => new Problem(null, $"mensagem morta em {message}")));
        if (after.Unprocessed > 0)
        {
            problems.Add(new Problem(null, $"{after.Unprocessed} mensagens ainda por tratar"));
        }

        // Nestes dois casos, o sistema costuma se recuperar, e as contas acima fecham.
        if (after.RefusedConnections > 0)
        {
            problems.Add(new Problem(null, $"o PostgreSQL recusou {after.RefusedConnections} conexões por falta de vaga"));
        }

        if (after.Restarts > before.Restarts)
        {
            problems.Add(new Problem(null, $"um serviço se encerrou sozinho, {after.Restarts - before.Restarts} vezes no total"));
        }

        return problems;
    }

    /// <param name="accepted">Os pedidos que a API aceitou durante as trocas.</param>
    /// <param name="after">Os bancos depois das trocas, e antes de qualquer queda.</param>
    public static IReadOnlyList<Problem> FindUpdateProblems(IReadOnlyList<Update> updates, IReadOnlySet<Guid> accepted, Snapshot after)
    {
        var problems = new List<Problem>();
        foreach (var (service, acceptedOrders, failedAttempts, shutdown) in updates)
        {
            if (acceptedOrders == 0)
            {
                problems.Add(new Problem(null, $"o teste não provou nada: nenhum pedido foi aceito na atualização de {service}"));
            }

            if (failedAttempts > 0)
            {
                problems.Add(new Problem(null, $"{failedAttempts} chamadas à API falharam na atualização de {service}"));
            }

            if (shutdown.ExitCode != 0 || shutdown.Duration > ShutdownLimit)
            {
                problems.Add(new Problem(
                    null, $"o {service} antigo não se encerrou direito: código {shutdown.ExitCode} em {shutdown.Duration.TotalSeconds:0} segundos"));
            }
        }

        // Sem nenhuma queda, só a falta de estoque explica um cancelamento.
        var orders = after.Orders.ToDictionary(order => order.Id, order => order.Status);
        var rejected = after.Reservations.Where(row => row.Status == "Rejected").Select(row => row.OrderId).ToHashSet();
        problems.AddRange(accepted
            .Where(id => orders.GetValueOrDefault(id) != "Confirmed" && !(orders.GetValueOrDefault(id) == "Cancelled" && rejected.Contains(id)))
            .Select(id => new Problem(id, $"foi aceito durante uma atualização e ficou em {orders.GetValueOrDefault(id) ?? "nenhum estado"}")));

        return problems;
    }

    private static IEnumerable<string> ProblemsOf(OrderRow order, bool reserved, List<LedgerRow> entries)
    {
        switch (order.Status)
        {
            case "Confirmed":
                if (entries is not [{ Type: "Charge" } charge])
                {
                    yield return $"está Confirmed com {entries.Count} lançamentos no gateway, e não com uma cobrança";
                }
                else if (charge.Amount != order.Total)
                {
                    yield return $"está Confirmed com cobrança de {charge.Amount}, e o total é {order.Total}";
                }

                if (!reserved)
                {
                    yield return "está Confirmed sem reserva de estoque";
                }

                break;

            case "Cancelled":
                var held = entries.Sum(entry => entry.Amount);
                if (held != 0)
                {
                    yield return $"está Cancelled com {held} retidos no gateway";
                }

                if (reserved)
                {
                    yield return "está Cancelled e ainda reserva estoque";
                }

                break;

            default:
                yield return $"não terminou: está em {order.Status}";
                break;
        }
    }

    private static IEnumerable<Problem> StockProblems(Snapshot before, Snapshot after, Dictionary<Guid, OrderRow> orders)
    {
        var sold = after.Items
            .Where(item => orders.GetValueOrDefault(item.OrderId)?.Status == "Confirmed")
            .GroupBy(item => item.Sku)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity));
        foreach (var (sku, initial) in before.Stock)
        {
            var (available, gone) = (after.Stock.GetValueOrDefault(sku), sold.GetValueOrDefault(sku));
            if (initial != available + gone)
            {
                yield return new Problem(null, $"estoque de {sku}: havia {initial}, há {available} e foram vendidos {gone}");
            }
        }
    }
}
