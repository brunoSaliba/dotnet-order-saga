using System.Text.RegularExpressions;
using OrderSaga.IntegrationTests;

namespace OrderSaga.UnitTests;

/// <summary>O cluster e o Compose usam as mesmas imagens de terceiros, para um não provar algo que o outro não tem.</summary>
public sealed partial class ManifestTests
{
    [Fact]
    public void Cluster_uses_the_same_third_party_images_as_compose()
    {
        var compose = ThirdPartyImages(File.ReadAllText(Repository.PathTo("docker-compose.yml")));
        var cluster = ThirdPartyImages(string.Concat(
            new[] { "postgres", "rabbitmq", "grafana" }.Select(name => File.ReadAllText(Repository.PathTo("deploy", "kubernetes", $"{name}.yaml")))));

        Assert.Equal(3, cluster.Count);
        Assert.Equal(compose, cluster);
    }

    private static SortedSet<string> ThirdPartyImages(string yaml) => new(Image().Matches(yaml).Select(match => match.Groups[1].Value), StringComparer.Ordinal);

    [GeneratedRegex(@"image:\s*(\S+@sha256:[0-9a-f]{64})")]
    private static partial Regex Image();
}
