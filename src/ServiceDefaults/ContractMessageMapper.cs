using System.Diagnostics;
using OrderSaga.Contracts;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ.Internal;

namespace OrderSaga.ServiceDefaults;

/// <summary>
/// Lê do RabbitMQ só o que o sistema usa: id, tipo, conteúdo e rastreamento. O padrão do Wolverine confia em
/// cabeçalhos escritos por quem envia, e com eles um serviço poderia desviar os comandos de outro, agendar mensagens
/// na fila dele ou prendê-lo tentando responder a um endereço inválido.
/// </summary>
internal sealed class ContractMessageMapper(IRabbitMqEnvelopeMapper standard) : IRabbitMqEnvelopeMapper
{
    /// <summary>O nome dado a uma mensagem recusada. Nenhum consumidor o conhece, então ela vai para as mortas.</summary>
    private const string RefusedMessageType = "refused";

    private const string TraceHeader = "parent-id";

    private static readonly HashSet<string> ContractNames =
        [.. typeof(Topology).Assembly.GetExportedTypes().Select(type => type.FullName!)];

    public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming)
    {
        envelope.Id = Guid.TryParse(incoming.MessageId, out var id) && id != Guid.Empty ? id : Guid.CreateVersion7();
        // Fixo: outro formato faria o Wolverine abrir a mensagem com um leitor interno.
        envelope.ContentType = "application/json";
        envelope.ParentId = ReadTrace(incoming);

        // O Wolverine conhece também tipos internos, e um deles reenvia o próprio conteúdo ao destino escrito nele.
        // O nome é trocado, em vez de a mensagem falhar aqui, para ela seguir recusada se for reprocessada.
        if (incoming.Type is null || (ContractNames.Contains(incoming.Type) && !HasNullCharacter(envelope)))
        {
            envelope.MessageType = incoming.Type;
        }
        else
        {
            envelope.MessageType = RefusedMessageType;
            envelope.Headers["refused-type"] = incoming.Type;
        }
    }

    public void MapEnvelopeToOutgoing(Envelope envelope, IBasicProperties outgoing) => standard.MapEnvelopeToOutgoing(envelope, outgoing);

    // O erro de leitura do JSON cita o nome do campo, e o PostgreSQL não grava texto com o caractere nulo. Sem conseguir
    // guardar a mensagem como morta, o Wolverine a tentaria de novo para sempre.
    private static bool HasNullCharacter(Envelope envelope) => envelope.Body.Span.IndexOf("\\u0000"u8) >= 0;

    private static string? ReadTrace(IReadOnlyBasicProperties incoming)
    {
        var value = incoming.Headers?.TryGetValue(TraceHeader, out var raw) == true && raw is byte[] bytes
            ? System.Text.Encoding.ASCII.GetString(bytes)
            : null;

        return ActivityContext.TryParse(value, null, out _) ? value : null;
    }
}
