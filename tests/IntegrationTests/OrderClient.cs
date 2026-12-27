using System.Net.Http.Json;
using System.Text.Json;

namespace OrderSaga.IntegrationTests;

/// <summary>Chamadas à API de pedidos, feitas como um cliente externo: só HTTP e JSON.</summary>
internal static class OrderClient
{
    public static Task<HttpResponseMessage> PlaceOrderAsync(this HttpClient client, string? key, params (string Sku, int Quantity)[] items) =>
        client.PlaceOrderAsync(key, new { items = items.Select(item => new { sku = item.Sku, quantity = item.Quantity }) });

    public static async Task<HttpResponseMessage> PlaceOrderAsync(this HttpClient client, string? key, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<Guid> IdAsync(this HttpResponseMessage response) =>
        (await response.JsonAsync()).GetProperty("id").GetGuid();

    // Lido como texto, que o HttpClient guarda: o corpo pode ser consultado mais de uma vez.
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    /// <summary>Consulta o pedido até ele chegar ao status esperado.</summary>
    public static async Task<JsonElement> WaitForStatusAsync(this HttpClient client, Guid id, string status, TimeSpan? limit = null)
    {
        var order = default(JsonElement);
        await Eventually.TrueAsync(
            async () =>
            {
                order = await client.GetFromJsonAsync<JsonElement>($"/orders/{id}", TestContext.Current.CancellationToken);
                return order.GetProperty("status").GetString() == status;
            },
            () => $"O pedido não chegou a {status}: {order}",
            limit);

        return order;
    }
}
