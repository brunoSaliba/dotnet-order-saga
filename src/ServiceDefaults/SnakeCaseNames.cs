using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace OrderSaga.ServiceDefaults;

public static partial class SnakeCaseNames
{
    /// <summary>
    /// Troca os nomes do EF pelo padrão do PostgreSQL (<c>UnitPrice</c> vira <c>unit_price</c>), para que
    /// consultas à mão não precisem de aspas. Deve ser a última chamada de <c>OnModelCreating</c>.
    /// </summary>
    public static void UseSnakeCaseNames(this ModelBuilder model)
    {
        foreach (var entity in model.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.GetColumnName()));
            }

            foreach (var key in entity.GetKeys())
            {
                key.SetName(ToSnakeCase(key.GetName()!));
            }

            foreach (var foreignKey in entity.GetForeignKeys())
            {
                foreignKey.SetConstraintName(ToSnakeCase(foreignKey.GetConstraintName()!));
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName(ToSnakeCase(index.GetDatabaseName()!));
            }
        }
    }

    private static string ToSnakeCase(string name) => WordStart().Replace(name, "_").ToLowerInvariant();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex WordStart();
}
