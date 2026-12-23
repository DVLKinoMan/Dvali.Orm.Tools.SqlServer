using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Dvali.Orm.Tools.SqlServer;

internal static class DbContextCodeGenerator
{
    public static string Generate(
        IEnumerable<string> entityClassNames,
        string? entitiesNamespace,
        string? contextNamespace,
        IReadOnlyDictionary<string, string>? tableNames = null)
    {
        ArgumentNullException.ThrowIfNull(entityClassNames);

        var entityNames = entityClassNames.ToArray();
        var setProperties = entityNames
            .Select(entityName => (EntityName: entityName, PropertyName: Pluralize(entityName)))
            .ToArray();
        var duplicateProperty = setProperties
            .GroupBy(item => item.PropertyName, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateProperty is not null)
            throw new InvalidOperationException($"Multiple entities map to DbContext property '{duplicateProperty.Key}'.");

        var source = new StringBuilder();
        source.AppendLine("using Dvali.Orm;");
        source.AppendLine("using DvlSql;");
        if (!string.IsNullOrWhiteSpace(entitiesNamespace) &&
            !string.Equals(entitiesNamespace, contextNamespace, StringComparison.Ordinal))
            source.AppendLine($"using {entitiesNamespace};");
        source.AppendLine();

        if (!string.IsNullOrWhiteSpace(contextNamespace))
        {
            source.AppendLine($"namespace {contextNamespace};");
            source.AppendLine();
        }

        source.AppendLine("public class DbContext(");
        source.AppendLine("    DvlSqlDbContextOptions options,");
        source.AppendLine("    IDvlSql dvlSql,");
        source.AppendLine("    IDvlSqlCache cache,");
        source.AppendLine("    INameProvider provider,");
        source.AppendLine("    IDtoMapper dtoMapper)");
        source.AppendLine("    : DvlSqlDbContext(options, dvlSql, cache, provider, dtoMapper)");
        source.AppendLine("{");

        foreach (var (entityName, propertyName) in setProperties)
        {
            if (tableNames is not null)
                source.AppendLine($"    [global::DvlSql.Domain.Name({SymbolDisplay.FormatLiteral(tableNames[entityName], true)})]");
            source.AppendLine($"    public DvlSqlDbSet<{entityName}> {propertyName} => Set<{entityName}>();");
            source.AppendLine();
        }

        source.AppendLine("}");
        return source.ToString();
    }

    private static string Pluralize(string entityName)
    {
        if (entityName.EndsWith("y", StringComparison.OrdinalIgnoreCase) && entityName.Length > 1 &&
            "aeiou".IndexOf(char.ToLowerInvariant(entityName[^2])) < 0)
            return entityName[..^1] + "ies";

        if (entityName.EndsWith("s", StringComparison.OrdinalIgnoreCase) ||
            entityName.EndsWith("x", StringComparison.OrdinalIgnoreCase) ||
            entityName.EndsWith("ch", StringComparison.OrdinalIgnoreCase) ||
            entityName.EndsWith("sh", StringComparison.OrdinalIgnoreCase))
            return entityName + "es";

        return entityName + "s";
    }
}
