using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace OrderSaga.ServiceDefaults;

public static class DatabaseExtensions
{
    /// <summary>Registra o contexto do serviço e a verificação de saúde do banco.</summary>
    public static WebApplicationBuilder AddServiceDatabase<TContext>(this WebApplicationBuilder builder)
        where TContext : DbContext
    {
        var connectionString = builder.Configuration.GetDatabaseConnectionString();

        builder.Services.AddDbContext<TContext>(
            options => options.UseNpgsql(connectionString),
            optionsLifetime: ServiceLifetime.Singleton);
        builder.Services.AddHealthChecks().AddDbContextCheck<TContext>("database", tags: [HealthEndpoints.ReadyTag]);

        return builder;
    }

    internal static string GetDatabaseConnectionString(this IConfiguration configuration)
    {
        var database = configuration.GetRequiredSection("Database");

        return new NpgsqlConnectionStringBuilder
        {
            Host = database["Host"],
            Port = database.GetValue("Port", 5432),
            Database = database["Name"],
            Username = database["Username"],
            Password = database["Password"],
            Timeout = 5,
            // A imagem não tem Kerberos, e a tentativa de carregá-lo sujaria o log.
            GssEncryptionMode = GssEncryptionMode.Disable,
            // Sem isto, erros do Npgsql poderiam expor a senha pela connection string.
            PersistSecurityInfo = false,
        }.ConnectionString;
    }
}
