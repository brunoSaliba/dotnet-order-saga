using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace OrderSaga.Payments.Charging;

public sealed class GatewayOptions
{
    public const string Section = "Gateway";

    /// <summary>O endereço do gateway. Vem só da configuração: nenhuma mensagem escolhe para onde o Payments liga.</summary>
    public Uri? Url { get; set; }

    public bool IsValid() => Url is { IsAbsoluteUri: true, Scheme: "http" or "https" };
}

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
public sealed class GatewayClient(IOptions<GatewayOptions> options) : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        // Uma conexão eterna não perceberia uma mudança de DNS.
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        BaseAddress = options.Value.Url,
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 16 * 1024,
    };

    public Task<GatewayResult> ChargeAsync(Guid key, decimal amount, CancellationToken cancellationToken) =>
        PostAsync("charges", JsonContent.Create(new { key, amount }), cancellationToken);

    /// <summary>Estorna o que houver e bloqueia a chave. Só retorna se o gateway confirmar.</summary>
    public async Task VoidAsync(Guid key, CancellationToken cancellationToken)
    {
        var result = await PostAsync($"charges/{key}/void", content: null, cancellationToken);
        if (result != GatewayResult.Voided)
        {
            throw new UnknownGatewayResultException($"O gateway respondeu {result} a uma anulação.");
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task<GatewayResult> PostAsync(string path, HttpContent? content, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.PostAsync(path, content, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new UnknownGatewayResultException($"O gateway respondeu com o status {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            return JsonSerializer.Deserialize<Answer>(body, JsonSerializerOptions.Web)?.Result switch
            {
                "approved" => GatewayResult.Approved,
                "declined" => GatewayResult.Declined,
                "voided" => GatewayResult.Voided,
                _ => throw new UnknownGatewayResultException("O gateway respondeu sem um resultado conhecido."),
            };
        }
        // O timeout do HttpClient também chega como cancelamento. O do próprio serviço, ao desligar, segue adiante.
        catch (Exception error) when (error is HttpRequestException or JsonException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new UnknownGatewayResultException("O gateway não deu uma resposta completa.", error);
        }
    }

    private sealed record Answer(string? Result);
}
