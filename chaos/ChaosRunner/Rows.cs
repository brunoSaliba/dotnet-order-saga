namespace OrderSaga.ChaosRunner;

internal static class Rows
{
    /// <summary>Separa a saída do psql sem alinhamento: uma linha por registro, e as colunas com <c>|</c>.</summary>
    public static IReadOnlyList<string[]> Parse(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split('|'))];
}
