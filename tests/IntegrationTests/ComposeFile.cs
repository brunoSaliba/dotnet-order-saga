using System.Diagnostics;
using System.Text.Json;

namespace OrderSaga.IntegrationTests;

/// <summary>O docker-compose.yml já interpretado pelo próprio Docker, com âncoras e padrões resolvidos.</summary>
internal static class ComposeFile
{
    private static readonly Lazy<JsonElement> Configuration = new(Load);

    public static IEnumerable<JsonProperty> Services => Configuration.Value.GetProperty("services").EnumerateObject();

    public static string ImageOf(string service) =>
        Services.Single(property => property.Name == service).Value.GetProperty("image").GetString()!;

    public static string[] CommandOf(string service) =>
        [.. Services.Single(property => property.Name == service).Value.GetProperty("command").EnumerateArray().Select(part => part.GetString()!)];

    private static JsonElement Load()
    {
        var start = new ProcessStartInfo("docker", ["compose", "-f", Repository.PathTo("docker-compose.yml"), "config", "--format", "json"])
        {
            RedirectStandardOutput = true,
        };
        using var process = Process.Start(start)!;
        var json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);

        return JsonDocument.Parse(json).RootElement;
    }
}
