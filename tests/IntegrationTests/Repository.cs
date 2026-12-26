namespace OrderSaga.IntegrationTests;

internal static class Repository
{
    public static string Root { get; } = FindRoot();

    public static string PathTo(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OrderSaga.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("OrderSaga.slnx não encontrado acima da pasta de testes.");
    }
}
