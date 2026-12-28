using OrderSaga.ChaosRunner;

namespace OrderSaga.UnitTests;

/// <summary>Critério A12: sem estes testes, o de caos poderia passar por não conferir nada.</summary>
public sealed class ChaosVerificationTests
{
    private const string Sku = "CANETA-AZUL";

    private static readonly Guid Confirmed = Guid.NewGuid();
    private static readonly Guid Refunded = Guid.NewGuid();
    private static readonly Guid Rejected = Guid.NewGuid();

    // Um pedido de antes do teste, que não entra nas contas.
    private static readonly Guid Earlier = Guid.NewGuid();

    private static readonly Snapshot Before = new(
        [new(Earlier, "Confirmed", 5m)],
        [new(Earlier, Sku, 2)],
        [new(Earlier, "Reserved", 1)],
        [new(Earlier, "Charge", 5m)],
        new Dictionary<string, int> { [Sku] = 10 },
        ["inventory: ReserveStock antiga"],
        Unprocessed: 0,
        RefusedConnections: 0,
        Restarts: 1);

    private static readonly Snapshot After = new(
        [.. Before.Orders, new(Confirmed, "Confirmed", 7.5m), new(Refunded, "Cancelled", 2.5m), new(Rejected, "Cancelled", 2.5m)],
        [.. Before.Items, new(Confirmed, Sku, 3), new(Refunded, Sku, 1), new(Rejected, Sku, 1)],
        [.. Before.Reservations, new(Confirmed, "Reserved", 1), new(Refunded, "Released", 1), new(Rejected, "Rejected", 0)],
        [.. Before.Ledger, new(Confirmed, "Charge", 7.5m), new(Refunded, "Charge", 2.5m), new(Refunded, "Refund", -2.5m)],
        new Dictionary<string, int> { [Sku] = 7 },
        Before.DeadMessages,
        Unprocessed: 0,
        RefusedConnections: 0,
        Before.Restarts);

    public static TheoryData<string, Func<Snapshot, Snapshot>> Defects => new()
    {
        { "não existe", after => after with { Orders = [.. after.Orders.Where(order => order.Id != Rejected)] } },
        { "a API não o aceitou", after => after with { Orders = [.. after.Orders, new(Guid.NewGuid(), "Cancelled", 1m)] } },
        { "não terminou", after => WithStatus(after, Rejected, "Cancelling") },
        { "e não com uma cobrança", after => after with { Ledger = [.. after.Ledger.Where(entry => entry.Key != Confirmed)] } },
        { "e não com uma cobrança", after => after with { Ledger = [.. after.Ledger, new(Confirmed, "Refund", -7.5m)] } },
        { "e o total é", after => after with { Ledger = [.. after.Ledger.Where(entry => entry.Key != Confirmed), new(Confirmed, "Charge", 9m)] } },
        { "sem reserva de estoque", after => WithReservation(after, new(Confirmed, "Released", 1)) },
        { "retidos no gateway", after => after with { Ledger = [.. after.Ledger.Where(entry => entry.Type != "Refund")] } },
        { "ainda reserva estoque", after => WithReservation(after, new(Refunded, "Reserved", 1)) },
        { "não pertence a nenhum pedido", after => after with { Ledger = [.. after.Ledger, new(Guid.NewGuid(), "Charge", 7.5m)] } },
        { "nunca decidiu a reserva", after => WithReservation(after, new(Refunded, "Released", 0)) },
        { "estoque de", after => after with { Stock = new Dictionary<string, int> { [Sku] = 6 } } },
        { "mensagem morta", after => after with { DeadMessages = [.. after.DeadMessages, "payments: ChargePayment nova"] } },
        { "ainda por tratar", after => after with { Unprocessed = 1 } },
        { "conexões por falta de vaga", after => after with { RefusedConnections = 1 } },
        { "se encerrou sozinho", after => after with { Restarts = after.Restarts + 1 } },
    };

    [Fact]
    public void Correct_outcome_has_no_problems() => Assert.Empty(FindProblems(After));

    // Um só problema: cada defeito é apontado pela regra dele, e não por acaso por outra.
    [Theory]
    [MemberData(nameof(Defects), DisableDiscoveryEnumeration = true)]
    public void Each_defect_is_reported(string expected, Func<Snapshot, Snapshot> breakIt) =>
        Assert.Contains(expected, Assert.Single(FindProblems(breakIt(After))).Description, StringComparison.Ordinal);

    private static IReadOnlyList<Problem> FindProblems(Snapshot after)
    {
        var accepted = new HashSet<Guid> { Confirmed, Refunded, Rejected };

        return Verification.FindProblems(Before, after, accepted, acceptedWithoutBroker: accepted);
    }

    private static Snapshot WithStatus(Snapshot after, Guid id, string status) =>
        after with { Orders = [.. after.Orders.Select(order => order.Id == id ? order with { Status = status } : order)] };

    private static Snapshot WithReservation(Snapshot after, ReservationRow changed) =>
        after with { Reservations = [.. after.Reservations.Where(row => row.OrderId != changed.OrderId), changed] };
}
