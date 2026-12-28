using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;

namespace OrderSaga.ChaosRunner;

public enum Phase
{
    Normal,
    Updating,
    PaymentsDown,
    BrokerDown,
}

/// <summary>Os clientes: enviam pedidos sem parar e insistem, com a mesma chave, até ter resposta.</summary>
public sealed class Load(HttpClient api)
{
    public const string ScarceSku = "REGUA-30CM";
    public static readonly string[] Skus = ["CANETA-AZUL", "LAPIS-HB"];

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1.0 / 3);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, Phase> _accepted = new();
    private readonly ConcurrentBag<Task> _pending = [];
    private readonly ConcurrentBag<string> _unanswered = [];
    private int _sent;
    private int _failedAttempts;
    private volatile Phase _phase;

    /// <summary>O que está acontecendo com o ambiente agora. Cada pedido é contado na fase em que a resposta chegou.</summary>
    public Phase Phase
    {
        get => _phase;
        set => _phase = value;
    }

    public int FailedAttempts => _failedAttempts;

    /// <summary>Pedidos sem resposta, que podem ou não existir. Com algum, o teste não consegue concluir nada.</summary>
    public IReadOnlyCollection<string> Unanswered => _unanswered;

    public IReadOnlySet<Guid> Accepted => _accepted.Keys.ToHashSet();

    public IReadOnlySet<Guid> AcceptedDuring(Phase phase) =>
        _accepted.Where(order => order.Value == phase).Select(order => order.Key).ToHashSet();

    /// <summary>Envia no ritmo normal até o cancelamento e espera as respostas que faltam.</summary>
    /// <param name="stopSending">Para de criar pedidos.</param>
    /// <param name="abort">Desiste também dos que estão em curso.</param>
    public async Task RunAsync(CancellationToken stopSending, CancellationToken abort)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stopSending))
            {
                Send(abort);
            }
        }
        catch (OperationCanceledException) when (stopSending.IsCancellationRequested)
        {
        }

        await Task.WhenAll(_pending);
    }

    public void SendBurst(int orders, CancellationToken abort)
    {
        for (var i = 0; i < orders; i++)
        {
            Send(abort);
        }
    }

    private void Send(CancellationToken abort)
    {
        var number = Interlocked.Increment(ref _sent);
        _pending.Add(PlaceAsync(ItemsOf(number), abort));
    }

    // Um em cada 25 pede o produto quase sem estoque, e um em cada 5 pede dois produtos.
    private static object[] ItemsOf(int number)
    {
        if (number % 25 == 0)
        {
            return [new { sku = ScarceSku, quantity = 2 }];
        }

        var quantity = 1 + number % 2;

        return number % 5 == 0
            ? [.. Skus.Select(sku => new { sku, quantity })]
            : [new { sku = Skus[number / 2 % Skus.Length], quantity }];
    }

    private async Task PlaceAsync(object[] items, CancellationToken abort)
    {
        var key = $"caos-{Guid.NewGuid():N}";
        var clock = Stopwatch.StartNew();
        string failure;
        do
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = JsonContent.Create(new { items }) };
                request.Headers.Add("Idempotency-Key", key);
                using var response = await api.SendAsync(request, abort);
                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    var created = await response.Content.ReadFromJsonAsync<Created>(abort);
                    _accepted[created!.Id] = Phase;
                    return;
                }

                failure = $"status {(int)response.StatusCode}";
                if (response.StatusCode < HttpStatusCode.InternalServerError)
                {
                    break;
                }
            }
            // O timeout do HttpClient também chega como cancelamento.
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !abort.IsCancellationRequested)
            {
                failure = error.GetType().Name;
            }

            Interlocked.Increment(ref _failedAttempts);
            await Task.Delay(TimeSpan.FromSeconds(1), abort);
        }
        while (clock.Elapsed < GiveUpAfter);

        _unanswered.Add(failure);
    }

    private sealed record Created(Guid Id);
}
