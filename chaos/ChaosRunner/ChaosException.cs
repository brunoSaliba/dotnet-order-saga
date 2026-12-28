namespace OrderSaga.ChaosRunner;

/// <summary>O teste não pôde continuar. A mensagem já diz o motivo a quem o rodou.</summary>
public sealed class ChaosException(string message) : Exception(message);
