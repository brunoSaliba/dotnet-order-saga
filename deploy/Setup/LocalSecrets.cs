using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrderSaga.Contracts;

namespace OrderSaga.Setup;

/// <summary>
/// Gera as senhas do ambiente local e as definições do RabbitMQ. Nenhum valor tem padrão no repositório.
/// </summary>
public static class LocalSecrets
{
    public const string RabbitDefinitionsFile = "rabbitmq_definitions.json";
    public const string Provisioner = "provisioner";

    private static readonly string[] Databases = ["orders", "inventory", "payments", "gateway"];

    public static string FindDefaultDirectory()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OrderSaga.slnx")))
            {
                return Path.Combine(directory.FullName, "deploy", ".secrets");
            }
        }

        throw new InvalidOperationException("Rode o comando dentro do repositório ou informe a pasta de destino.");
    }

    /// <summary>
    /// Cria os segredos se a pasta ainda não existir. Trocar senhas com os volumes já criados
    /// quebraria o ambiente, então uma pasta existente nunca é alterada.
    /// </summary>
    public static bool Create(string directory)
    {
        if (Directory.Exists(directory))
        {
            return false;
        }

        // Grava ao lado e renomeia no fim: uma falha no meio não deixa um conjunto incompleto.
        var temporary = $"{directory}.{Guid.NewGuid():N}.tmp";
        CreatePrivateDirectory(temporary);

        Write(temporary, "postgres_password", NewPassword());
        foreach (var database in Databases)
        {
            Write(temporary, $"{database}_owner_password", NewPassword());
            Write(temporary, $"{database}_app_password", NewPassword());
        }

        var users = Topology.Services
            .Select(service => new BrokerUser(
                service.Name,
                NewPassword(),
                Configure: "^$",
                Write: AnyOf([service.Exchange]),
                Read: AnyOf(service.Queues)))
            .Append(ProvisionerUser())
            .ToList();
        foreach (var user in users)
        {
            Write(temporary, $"rabbitmq_{user.Name}_password", user.Password);
        }

        Write(temporary, RabbitDefinitionsFile, RabbitDefinitions(users));
        Directory.Move(temporary, directory);

        return true;
    }

    private static BrokerUser ProvisionerUser()
    {
        var pattern = AnyOf(Topology.Services.SelectMany(service => service.Queues.Append(service.Exchange)));

        return new BrokerUser(Provisioner, NewPassword(), pattern, pattern, pattern);
    }

    private static string RabbitDefinitions(IEnumerable<BrokerUser> users)
    {
        var all = users.ToList();

        return JsonSerializer.Serialize(new
        {
            vhosts = new[] { new { name = "/" } },
            users = all.Select(user => new
            {
                name = user.Name,
                password_hash = HashForRabbit(user.Password),
                hashing_algorithm = "rabbit_password_hashing_sha256",
                tags = Array.Empty<string>(),
            }),
            permissions = all.Select(user => new
            {
                user = user.Name,
                vhost = "/",
                configure = user.Configure,
                write = user.Write,
                read = user.Read,
            }),
        });
    }

    // Formato do RabbitMQ: base64(sal de 4 bytes + SHA-256(sal + senha)).
    private static string HashForRabbit(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(4);
        var hash = SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(password)]);

        return Convert.ToBase64String([.. salt, .. hash]);
    }

    /// <summary>Uma expressão regular que aceita só estes nomes, por inteiro.</summary>
    private static string AnyOf(IEnumerable<string> names) =>
        $"^({string.Join('|', names.Select(name => name.Replace(".", @"\.", StringComparison.Ordinal)))})$";

    private static string NewPassword() => RandomNumberGenerator.GetHexString(48, lowercase: true);

    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }

        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // No Linux, os contêineres rodam com outro usuário e precisam ler o arquivo montado.
    // A pasta, fechada para os demais usuários da máquina, é o que protege os arquivos no host.
    private static void Write(string directory, string name, string value)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, value);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    private sealed record BrokerUser(string Name, string Password, string Configure, string Write, string Read);
}
