using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Polly;

namespace OrderSaga.Payments.Charging;

public enum GatewayResult
{
    Approved,
    Declined,
    Voided,
}

/// <summary>
/// Não se sabe o que o gateway fez: ele não respondeu, ou respondeu algo que não é um resultado. O valor pode ter
/// sido cobrado, então isto nunca conta como recusa. Repetir com a mesma chave descobre o resultado.
/// </summary>
public sealed class UnknownGatewayResultException(string message, Exception? cause = null) : Exception(message, cause);

/// <summary>Chama o gateway com o id do pedido como chave, o que torna seguro repetir qualquer chamada.</summary>
/// <remarks>
/// Uma única instância com o próprio <see cref="HttpClient"/>. O Wolverine gera o código dos consumidores antes da
/// execução e não aceita os clientes criados por fábrica do <c>AddHttpClient</c>.
/// </remarks>
public sealed class GatewayClient(IOptions<GatewayOptions> options, GatewayProtection protection) : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        // Uma conexão eterna não perceberia uma mudança de DNS.
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        BaseAddress = options.Value.Url,
        // O limite é o do GatewayProtection. O daqui chegaria como cancelamento, que o circuito não conta como falha.
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 16 * 1024,
    };

    public Task<GatewayResult> ChargeAsync(Guid key, decimal amount, CancellationToken cancellationToken) =>
        PostAsync("charges", new { key, amount }, cancellationToken);

    /// <summary>Estorna o que houver e bloqueia a chave. Só retorna se o gateway confirmar.</summary>
    public async Task VoidAsync(Guid key, CancellationToken cancellationToken)
    {
        var result = await PostAsync($"charges/{key}/void", body: null, cancellationToken);
        if (result != GatewayResult.Voided)
        {
            throw new UnknownGatewayResultException($"O gateway respondeu {result} a uma anulação.");
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task<GatewayResult> PostAsync(string path, object? body, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await protection.RunAsync(token => SendAsync(path, body, token), cancellationToken);

            return JsonSerializer.Deserialize<Answer>(answer, JsonSerializerOptions.Web)?.Result switch
            {
                "approved" => GatewayResult.Approved,
                "declined" => GatewayResult.Declined,
                "voided" => GatewayResult.Voided,
                _ => throw new UnknownGatewayResultException("O gateway respondeu sem um resultado conhecido."),
            };
        }
        // ExecutionRejectedException é a base do timeout e do circuito aberto. O desligamento do serviço segue adiante.
        catch (Exception error) when (error is HttpRequestException or JsonException or ExecutionRejectedException)
        {
            throw new UnknownGatewayResultException("O gateway não deu uma resposta completa.", error);
        }
    }

    private async Task<byte[]> SendAsync(string path, object? body, CancellationToken cancellationToken)
    {
        using var content = body is null ? null : JsonContent.Create(body);
        // Só retorna com o corpo inteiro na memória, então o timeout e o limite de tamanho valem para ele também.
        using var response = await _http.PostAsync(path, content, cancellationToken);

        return response.StatusCode switch
        {
            HttpStatusCode.OK => await response.Content.ReadAsByteArrayAsync(cancellationToken),
            >= HttpStatusCode.InternalServerError => throw new HttpRequestException(
                $"O gateway respondeu com o status {(int)response.StatusCode}.", inner: null, response.StatusCode),
            // Não é uma falha passageira do gateway: repetir na hora não ajudaria.
            _ => throw new UnknownGatewayResultException($"O gateway respondeu com o status {(int)response.StatusCode}."),
        };
    }

    private sealed record Answer(string? Result);
}
