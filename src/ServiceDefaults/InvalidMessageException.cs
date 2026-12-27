namespace OrderSaga.ServiceDefaults;

/// <summary>
/// O conteúdo da mensagem nunca será aceito. Tentar de novo não adianta, então ela vai direto para as mortas.
/// </summary>
public sealed class InvalidMessageException(string message) : Exception(message);
