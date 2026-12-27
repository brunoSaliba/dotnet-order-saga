using System.Collections.Concurrent;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace OrderSaga.IntegrationTests;

internal sealed record GatewayAnswer(int Status, string Body, string? Location = null);

/// <summary>
/// O que fazer com uma chamada. <paramref name="forward"/> a repassa ao gateway. Uma exceção derruba a conexão.
/// </summary>
internal delegate Task<GatewayAnswer> GatewayBehavior(Func<Task<GatewayAnswer>> forward);

/// <summary>Fica entre o Payments e o gateway. Repassa as chamadas e pode segurar ou trocar a resposta.</summary>
internal sealed class GatewayProxy : IAsyncDisposable
{
    public const string Charge = "charge";
    public const string Void = "void";

    private readonly WebApplication _app;
    private readonly HttpClient _gateway;
    private readonly ConcurrentDictionary<(string Operation, Guid Key), GatewayBehavior> _behaviors = new();
    private readonly ConcurrentQueue<(string Operation, Guid Key)> _calls = new();

    private GatewayProxy(Uri gateway)
    {
        _gateway = new HttpClient { BaseAddress = gateway };
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Urls.Add("http://127.0.0.1:0");
        _app.MapPost("/charges", async context =>
        {
            var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
            await HandleAsync(context, Charge, JsonElement.Parse(body).GetProperty("key").GetGuid(), body);
        });
        _app.MapPost("/charges/{key:guid}/void", (HttpContext context, Guid key) => HandleAsync(context, Void, key, body: ""));
        // O destino dos redirecionamentos: quem seguir um recebe um resultado válido, sem ter chamado o gateway.
        _app.MapGet("/redirected/{result}", (string result) => Results.Json(new { result }));
    }

    public string Url => _app.Urls.Single();

    public static async Task<GatewayProxy> StartAsync(Uri gateway)
    {
        var proxy = new GatewayProxy(gateway);
        await proxy._app.StartAsync();

        return proxy;
    }

    /// <summary>Muda o que acontece com uma operação de um pedido ou, com <see cref="Guid.Empty"/>, de qualquer um.</summary>
    public void When(string operation, Guid key, GatewayBehavior behavior) => _behaviors[(operation, key)] = behavior;

    public void Reset(string operation, Guid key) => _behaviors.TryRemove((operation, key), out _);

    public int CallsOf(string operation, Guid key) => _calls.Count(call => call == (operation, key));

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _gateway.Dispose();
    }

    private async Task HandleAsync(HttpContext context, string operation, Guid key, string body)
    {
        _calls.Enqueue((operation, key));
        var behavior = _behaviors.GetValueOrDefault((operation, key)) ?? _behaviors.GetValueOrDefault((operation, Guid.Empty));

        async Task<GatewayAnswer> ForwardAsync()
        {
            using var content = new StringContent(body, Encoding.UTF8, MediaTypeNames.Application.Json);
            using var response = await _gateway.PostAsync(context.Request.Path.Value, content);

            return new GatewayAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        try
        {
            var answer = behavior is null ? await ForwardAsync() : await behavior(ForwardAsync);
            context.Response.StatusCode = answer.Status;
            context.Response.Headers.Location = answer.Location;
            await context.Response.WriteAsync(answer.Body);
        }
        catch (Exception)
        {
            context.Abort();
        }
    }
}
