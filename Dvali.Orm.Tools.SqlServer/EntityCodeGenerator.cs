// EntityCodeGenerator.cs
//
// Generates C# entity model source files (matching the DvlSqlEntityBase<TId> convention)
// from a List<DvlSqlCreateTableExpression> such as the one returned by GetAllTablesAsync().
//
// ASSUMPTIONS (adjust if your actual types differ):
//   - DvlSqlCreateColumnExpression.Type            -> System.Data.SqlDbType
//   - DvlSqlCreateColumnExpression.PrimaryKeyExpression -> has ColumnName (and ConstraintName)
//   - DvlSqlCreateColumnExpression.ForeignKeyExpression -> has ColumnName, ReferenceTableName,
//                                                            ReferenceColumnName (and ConstraintName)
//   - DvlSqlCreateTableExpression -> has TableName, SchemaName, ColumnExpressions
//   - Attributes [ForeignKey(Type)], [RemoveCascade], [Ignore] live in a namespace you'll
//     substitute for "Dvali.Orm.Attributes" below.
//
// USAGE:
//   var tables = await repository.GetAllTablesAsync();
//   var entities = EntityCodeGenerator.Generate(tables, new EntityGenerationOptions
//   {
//       Namespace = "MyApp.Entities"
//   });
//
//   foreach (var (tableName, sourceCode) in entities)
//       File.WriteAllText(Path.Combine(outputDir, $"{tableName}.cs"), sourceCode);

using System.Data;
using System.Text;
using DvlSql.Expressions;
using Humanizer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Dvali.Orm.Tools.SqlServer;

public class EntityGenerationOptions
{
    /// <summary>Namespace emitted at the top of each generated file.</summary>
    public string Namespace { get; set; } = "MyProject.Entities";

    /// <summary>Name of the generic base class, e.g. "DvlSqlEntityBase" for DvlSqlEntityBase&lt;TId&gt;.</summary>
    public string EntityBaseTypeName { get; set; } = "DvlSqlEntityBase";

    /// <summary>Namespace containing [ForeignKey], [RemoveCascade], [Ignore] attributes.</summary>
    public string AttributesNamespace { get; set; } = "DvlSql.Domain";

    /// <summary>
    /// Table names that should NOT get a reverse collection navigation property generated
    /// on the table(s) they reference (e.g. pure join/lookup tables you handle manually).
    /// </summary>
    public HashSet<string> ExcludeFromReverseNavigation { get; set; } = new();
}

public static class EntityCodeGenerator
{
    /// <summary>
    /// Generates one entity class per table. Returns a dictionary keyed by table name,
    /// value is the full C# source file content.
    /// </summary>
    public static Dictionary<string, (string ClassName, string SourceCode)> Generate(
        List<DvlSqlCreateTableExpression> tables,
        EntityGenerationOptions? options = null)
    {
        options ??= new EntityGenerationOptions();
        tables = tables.Where(table => !MigrationRunner.IsHistoryTable(table.Name)).ToList();

        // table name -> generated class name (PascalCase, singularized)
        var classNames = tables.ToDictionary(t => t.Name, t => ToClassName(t.Name));

        // referenced table -> list of (table that references it, fk column name)
        var reverseReferences = BuildReverseReferenceMap(tables);

        var result = new Dictionary<string, (string ClassName, string SourceCode)>();

        foreach (var table in tables)
            result[table.Name] = GenerateEntityClass(table, classNames, reverseReferences, options);

        return result;
    }

    /// <summary>
    /// Loads entity class files from a folder, parses them to extract table and column metadata,
    /// and returns a topologically sorted list of DvlSqlCreateTableExpressions 
    /// where tables without dependencies are created first.
    /// </summary>
    /// <param name="entitiesFolder">Path to folder containing generated entity class files</param>
    /// <param name="pluralizeTables">Whether to use plural table names.</param>
    /// <returns>Ordered list of DvlSqlCreateTableExpressions sorted by dependencies</returns>
    public static List<DvlSqlCreateTableExpression> GetOrderedTablesByDependencies(string entitiesFolder, bool pluralizeTables = false)
    {
        if (!Directory.Exists(entitiesFolder))
            throw new DirectoryNotFoundException($"Entities folder not found: {entitiesFolder}");

        var entityFiles = Directory.GetFiles(entitiesFolder, "*.cs", SearchOption.AllDirectories)
            .Where(filePath => System.Text.RegularExpressions.Regex.IsMatch(
                File.ReadAllText(filePath),
                @"\bclass\s+\w+\s*:\s*(?:[\w.]+\.)?DvlSqlEntityBase(?:\s*<[^>]+>)?(?=\s|,|\{)"))
            .ToArray();
        if (entityFiles.Length == 0)
            throw new InvalidOperationException($"No classes deriving from DvlSqlEntityBase were found under '{entitiesFolder}'.");
        var entityDataByTableName = new Dictionary<string, (string ClassName, string Content)>(StringComparer.OrdinalIgnoreCase);
        var dependencies = new Dictionary<string, HashSet<string>>();

        // First pass: collect all entity names and their content
        var tableNamesByClass = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var filePath in entityFiles)
        {
            var content = File.ReadAllText(filePath);
            var declarations = CSharpSyntaxTree.ParseText(content).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .Where(declaration => declaration.BaseList?.Types.Any(type =>
                    System.Text.RegularExpressions.Regex.IsMatch(type.Type.ToString(), @"(?:^|\.)DvlSqlEntityBase(?:\s*<|$)")) == true)
                .ToArray();
            if (declarations.Length != 1)
                throw new InvalidOperationException($"Expected exactly one entity class in '{filePath}', found {declarations.Length}.");

            var declaration = declarations[0];
            var className = declaration.Identifier.ValueText;
            var tableName = GetMappedName(declaration.AttributeLists) ?? className;
            if (pluralizeTables)
                tableName = tableName.EndsWith("Person", StringComparison.OrdinalIgnoreCase)
                    ? tableName + "s"
                    : tableName.Pluralize(inputIsKnownToBeSingular: false);
            if (!tableNamesByClass.TryAdd(className, tableName))
                throw new InvalidOperationException($"Multiple entity classes are named '{className}'.");
            if (!entityDataByTableName.TryAdd(tableName, (className, content)))
                throw new InvalidOperationException($"Multiple entities map to table '{tableName}'.");
            dependencies[tableName] = new HashSet<string>();
        }

        // Second pass: extract dependencies from foreign key attributes
        foreach (var (tableName, (className, content)) in entityDataByTableName)
        {
            var declaration = CSharpSyntaxTree.ParseText(content).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(item => item.Identifier.ValueText == className);
            foreach (var property in GetColumnProperties(declaration))
            {
                var referencedClassName = GetForeignKeyClass(property);
                if (referencedClassName is not null && tableNamesByClass.TryGetValue(referencedClassName, out var referencedTableName))
                    dependencies[tableName].Add(referencedTableName);
            }
        }

        // Topological sort using Kahn's algorithm
        var inDegree = new Dictionary<string, int>();
        var adjList = new Dictionary<string, List<string>>();

        foreach (var tableName in entityDataByTableName.Keys)
        {
            inDegree[tableName] = dependencies[tableName].Count;
            adjList[tableName] = new List<string>();
        }

        foreach (var (tableName, deps) in dependencies)
        {
            foreach (var dependencyTable in deps)
            {
                adjList[dependencyTable].Add(tableName);
            }
        }

        var queue = new Queue<string>();
        foreach (var tableName in entityDataByTableName.Keys.Where(t => inDegree[t] == 0))
            queue.Enqueue(tableName);

        var sortedTableNames = new List<string>();
        while (queue.Count > 0)
        {
            var tableName = queue.Dequeue();
            sortedTableNames.Add(tableName);

            foreach (var dependent in adjList[tableName])
            {
                inDegree[dependent]--;
                if (inDegree[dependent] == 0)
                    queue.Enqueue(dependent);
            }
        }

        // Check for circular dependencies
        if (sortedTableNames.Count != entityDataByTableName.Count)
            throw new InvalidOperationException("Circular dependency detected in entity foreign keys.");

        // Create DvlSqlCreateTableExpressions with parsed metadata
        var result = new List<DvlSqlCreateTableExpression>();
        foreach (var tableName in sortedTableNames)
        {
            var (className, content) = entityDataByTableName[tableName];
            var tableExpr = ParseEntityClassToTableExpression(tableName, className, content, tableNamesByClass);
            result.Add(tableExpr);
        }

        var tablesByName = result.ToDictionary(table => table.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var table in result)
        foreach (var column in table.ColumnExpressions)
        {
            var foreignKey = column.ForeignKeyExpression;
            if (foreignKey is null || !tablesByName.TryGetValue(foreignKey.ReferenceTableName, out var referencedTable))
                continue;
            var key = referencedTable.ColumnExpressions.FirstOrDefault(c => c.PrimaryKeyExpression is not null && c.AssociatedName == "Id");
            if (key is not null && key.Name != foreignKey.ReferenceColumnName)
                column.ForeignKeyExpression = new DvlSqlForeignKeyExpression(foreignKey.Name,
                    foreignKey.AssociatedTableName ?? table.Name, foreignKey.ColumnName, foreignKey.ReferenceTableName,
                    foreignKey.AssociatedColumnName ?? column.Name, key.Name);
        }

        return result;
    }

    private static DvlSqlCreateTableExpression ParseEntityClassToTableExpression(
        string tableName,
        string className,
        string fileContent,
        IReadOnlyDictionary<string, string> tableNamesByClass)
    {
        var declaration = CSharpSyntaxTree.ParseText(fileContent).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Single(item => item.Identifier.ValueText == className);
        var properties = declaration.Members.OfType<PropertyDeclarationSyntax>()
            .ToDictionary(property => property.Identifier.ValueText);
        var propertyNames = properties.ToDictionary(pair => pair.Key, pair => GetMappedName(pair.Value.AttributeLists));
        var propertySizes = properties.ToDictionary(pair => pair.Key, pair => GetDeclaredSize(pair.Value));
        var columns = new List<DvlSqlCreateColumnExpression>();
        var baseTypeMatch = System.Text.RegularExpressions.Regex.Match(
            fileContent,
            @"class\s+\w+\s*:\s*(?:[\w.]+\.)?DvlSqlEntityBase\s*<\s*([^>]+)\s*>");

        if (baseTypeMatch.Success)
        {
            var idTypeName = baseTypeMatch.Groups[1].Value.Trim();
            if (!TryMapClrTypeToSqlType(idTypeName, out var idSqlType))
                throw new InvalidOperationException($"Unsupported entity key type '{idTypeName}' in '{className}'.");

            var idSize = idSqlType == SqlDbType.NVarChar ? propertySizes.GetValueOrDefault("Id") ?? -1 : (int?)null;
            if (idSqlType == SqlDbType.NVarChar && idSize == -1)
                throw new InvalidOperationException($"String primary key '{className}.Id' needs a bounded [Size] because SQL Server cannot index nvarchar(max).");
            var idColumnName = propertyNames.GetValueOrDefault("Id") ?? "Id";
            var idColumn = new DvlSqlCreateColumnExpression(idColumnName, "Id")
            {
                Type = idSqlType,
                Size = idSize,
                IsNull = false,
                PrimaryKeyExpression = new DvlSqlPrimaryKeyExpression($"PK_{tableName}", idColumnName)
            };
            ConfigureAutoGeneration(idColumn, true, tableName, className);
            columns.Add(idColumn);
        }

        foreach (var property in GetColumnProperties(declaration))
        {
            var clrType = property.Type.ToString();
            var propertyName = property.Identifier.ValueText;
            var columnName = propertyNames.TryGetValue(propertyName, out var mappedName) ? mappedName ?? propertyName : propertyName;
            if (!TryMapClrTypeToSqlType(clrType, out var sqlType))
                continue;
            var foreignKeyClass = GetForeignKeyClass(property);
            var isPrimaryKey = HasAttribute(property, "PrimaryKey");

            var existingColumn = columns.FirstOrDefault(
                column => string.Equals(column.AssociatedName, propertyName, StringComparison.OrdinalIgnoreCase));
            if (existingColumn is not null)
            {
                if (!string.Equals(existingColumn.Name, columnName, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Mapping the inherited key '{className}.{propertyName}' to a different column is not supported.");
                existingColumn.Type = sqlType;
                existingColumn.Size = sqlType == SqlDbType.NVarChar ? propertySizes.GetValueOrDefault(propertyName) ?? -1 : null;
                existingColumn.IsNull = clrType.EndsWith("?", StringComparison.Ordinal);
                ConfigureAutoGeneration(existingColumn, true, tableName, className);
                continue;
            }

            var column = new DvlSqlCreateColumnExpression(columnName, propertyName)
            {
                Type = sqlType,
                Size = sqlType == SqlDbType.NVarChar ? propertySizes.GetValueOrDefault(propertyName) ?? -1 : null,
                IsNull = clrType.EndsWith("?", StringComparison.Ordinal)
            };
            ConfigureAutoGeneration(column, HasAttribute(property, "AutoGenerated"), tableName, className);

            if (isPrimaryKey)
            {
                if (column.Type == SqlDbType.NVarChar && column.Size == -1)
                    throw new InvalidOperationException($"String primary key '{className}.{propertyName}' needs a bounded [Size] because SQL Server cannot index nvarchar(max).");
                column.PrimaryKeyExpression = new DvlSqlPrimaryKeyExpression($"PK_{tableName}", columnName);
            }

            if (foreignKeyClass is not null)
            {
                var referencedTable = tableNamesByClass.TryGetValue(foreignKeyClass, out var mappedTable)
                    ? mappedTable : foreignKeyClass;
                column.ForeignKeyExpression = new DvlSqlForeignKeyExpression(
                    $"FK_{tableName}_{columnName}_{referencedTable}",
                    className,
                    columnName,
                    referencedTable,
                    propertyName,
                    "Id");
            }

            columns.Add(column);
        }

        if (columns.Count(column => column.IsIdentity) > 1)
            throw new InvalidOperationException($"SQL Server table '{tableName}' cannot contain more than one identity column.");
        var tableExpr = new DvlSqlCreateTableExpression(tableName, className);
        tableExpr.ColumnExpressions.AddRange(columns);
        return tableExpr;
    }

    private static IEnumerable<PropertyDeclarationSyntax> GetColumnProperties(ClassDeclarationSyntax declaration) =>
        declaration.Members.OfType<PropertyDeclarationSyntax>().Where(property =>
            property.Modifiers.Any(SyntaxKind.PublicKeyword) && !property.Modifiers.Any(SyntaxKind.StaticKeyword) &&
            !HasAttribute(property, "Ignore") && property.AccessorList is { } accessors &&
            accessors.Accessors.Count == 2 &&
            accessors.Accessors.Any(accessor => accessor.IsKind(SyntaxKind.GetAccessorDeclaration) && accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken) && accessor.Modifiers.Count == 0) &&
            accessors.Accessors.Any(accessor => accessor.IsKind(SyntaxKind.SetAccessorDeclaration) && accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken) && accessor.Modifiers.Count == 0));

    private static bool HasAttribute(PropertyDeclarationSyntax property, string name) =>
        property.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => attribute.Name.ToString().Split('.').Last() is var attributeName &&
                (attributeName == name || attributeName == name + "Attribute"));

    private static string? GetForeignKeyClass(PropertyDeclarationSyntax property)
    {
        var attribute = property.AttributeLists.SelectMany(list => list.Attributes)
            .FirstOrDefault(item => item.Name.ToString().Split('.').Last() is "ForeignKey" or "ForeignKeyAttribute");
        return attribute?.ArgumentList?.Arguments.FirstOrDefault()?.Expression is TypeOfExpressionSyntax typeOf
            ? typeOf.Type.ToString().Split('.').Last()
            : null;
    }

    private static void ConfigureAutoGeneration(DvlSqlCreateColumnExpression column, bool autoGenerated, string tableName, string className)
    {
        column.IsIdentity = autoGenerated && column.Type == SqlDbType.Int;
        if (column.IsIdentity && column.IsNull)
            throw new InvalidOperationException($"Auto-generated integer '{className}.{column.AssociatedName}' cannot be nullable.");
        var defaultValue = autoGenerated ? column.Type switch
        {
            SqlDbType.UniqueIdentifier => "NEWID()",
            SqlDbType.DateTime2 => "SYSDATETIME()",
            _ => null
        } : null;
        column.DefaultExpression = defaultValue is null
            ? null
            : new DvlSqlDefaultExpression($"DF_{tableName}_{column.Name}", defaultValue, column.Name);
    }

    private static string? GetMappedName(SyntaxList<AttributeListSyntax> attributeLists)
    {
        var attributes = attributeLists.SelectMany(list => list.Attributes)
            .Where(attribute => attribute.Name.ToString().Split('.').Last() is "Name" or "NameAttribute")
            .ToArray();
        if (attributes.Length == 0)
            return null;
        if (attributes.Length != 1 || attributes[0].ArgumentList?.Arguments.Count != 1 ||
            attributes[0].ArgumentList!.Arguments[0].Expression is not LiteralExpressionSyntax literal ||
            !literal.IsKind(SyntaxKind.StringLiteralExpression) || string.IsNullOrWhiteSpace(literal.Token.ValueText))
            throw new InvalidOperationException("A Name attribute must contain one non-empty string literal.");
        return literal.Token.ValueText;
    }

    private static int? GetDeclaredSize(PropertyDeclarationSyntax property)
    {
        var attributes = property.AttributeLists.SelectMany(list => list.Attributes)
            .Where(attribute => attribute.Name.ToString().Split('.').Last() is "Size" or "SizeAttribute")
            .ToArray();
        if (attributes.Length == 0)
            return null;
        if (attributes.Length != 1 || attributes[0].ArgumentList?.Arguments.Count != 1 ||
            attributes[0].ArgumentList!.Arguments[0].NameEquals is not null)
            throw new InvalidOperationException($"[Size] on '{property.Identifier.ValueText}' must contain one integer literal.");
        var expression = attributes[0].ArgumentList!.Arguments[0].Expression;
        var size = expression is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.UnaryMinusExpression) &&
                   unary.Operand is LiteralExpressionSyntax negative && negative.Token.Value is int negativeValue
            ? -negativeValue
            : expression is LiteralExpressionSyntax literal && literal.Token.Value is int value ? value : 0;
        if (size != -1 && size <= 0)
            throw new InvalidOperationException($"[Size] on '{property.Identifier.ValueText}' must be positive or -1.");
        if (!TryMapClrTypeToSqlType(property.Type.ToString(), out var sqlType) || sqlType != SqlDbType.NVarChar)
            throw new InvalidOperationException($"[Size] on '{property.Identifier.ValueText}' is only supported on string properties.");
        return size;
    }

    private static bool TryMapClrTypeToSqlType(string clrType, out SqlDbType sqlType)
    {
        var baseType = clrType.Trim().TrimEnd('?');
        if (baseType.StartsWith("global::", StringComparison.Ordinal))
            baseType = baseType["global::".Length..];
        baseType = baseType.Split('.').Last();

        sqlType = baseType switch
        {
            "int" or "Int32" => SqlDbType.Int,
            "long" or "Int64" => SqlDbType.BigInt,
            "short" or "Int16" => SqlDbType.SmallInt,
            "byte" or "Byte" => SqlDbType.TinyInt,
            "bool" or "Boolean" => SqlDbType.Bit,
            "decimal" or "Decimal" => SqlDbType.Decimal,
            "double" or "Double" => SqlDbType.Float,
            "float" or "Single" => SqlDbType.Real,
            "Guid" => SqlDbType.UniqueIdentifier,
            "DateTime" => SqlDbType.DateTime2,
            "DateTimeOffset" => SqlDbType.DateTimeOffset,
            "TimeSpan" => SqlDbType.Time,
            "byte[]" or "Byte[]" => SqlDbType.VarBinary,
            "string" or "String" => SqlDbType.NVarChar,
            _ => default
        };

        return baseType is "int" or "Int32" or "long" or "Int64" or "short" or "Int16" or "byte" or "Byte"
            or "bool" or "Boolean" or "decimal" or "Decimal" or "double" or "Double" or "float" or "Single"
            or "Guid" or "DateTime" or "DateTimeOffset" or "TimeSpan" or "byte[]" or "Byte[]" or "string" or "String";
    }

    private static Dictionary<string, List<(string ReferencingTable, string FkColumn)>> BuildReverseReferenceMap(
        List<DvlSqlCreateTableExpression> tables)
    {
        var map = new Dictionary<string, List<(string, string)>>();

        foreach (var table in tables)
        {
            foreach (var column in table.ColumnExpressions)
            {
                var fk = column.ForeignKeyExpression;
                if (fk is null)
                    continue;

                var refTable = FirstToken(fk.ReferenceTableName);
                if (string.IsNullOrEmpty(refTable))
                    continue;

                if (!map.TryGetValue(refTable, out var list))
                {
                    list = new List<(string, string)>();
                    map[refTable] = list;
                }

                list.Add((table.Name, column.Name));
            }
        }

        return map;
    }

    private static (string ClassName, string SourceCode) GenerateEntityClass(
        DvlSqlCreateTableExpression table,
        Dictionary<string, string> classNames,
        Dictionary<string, List<(string ReferencingTable, string FkColumn)>> reverseReferences,
        EntityGenerationOptions options)
    {
        var className = classNames[table.Name];

        var pkColumn = table.ColumnExpressions.FirstOrDefault(c => c.PrimaryKeyExpression is not null);
        var pkClrType = pkColumn is not null ? MapSqlTypeToClr(pkColumn.Type!.Value, isNullable: false) : "int";

        var sb = new StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine($"using {options.AttributesNamespace};");
        sb.AppendLine();
        sb.AppendLine($"namespace {options.Namespace};");
        sb.AppendLine();
        sb.AppendLine($"public class {className} : {options.EntityBaseTypeName}<{pkClrType}>");
        sb.AppendLine("{");

        if (pkColumn is { Size: > 0 } && pkClrType == "string")
        {
            if (!string.Equals(pkColumn.Name, "Id", StringComparison.Ordinal))
                sb.AppendLine($"    [Name({SymbolDisplay.FormatLiteral(pkColumn.Name, true)})]");
            sb.AppendLine($"    [Size({pkColumn.Size.Value})]");
            sb.AppendLine("    [PrimaryKey]");
            sb.AppendLine("    [AutoGenerated]");
            sb.AppendLine("    public override string Id { get => base.Id; set => base.Id = value; }");
            sb.AppendLine();
        }

        var navProperties = new List<(string Type, string Name)>();

        foreach (var column in table.ColumnExpressions)
        {
            if (column == pkColumn)
                continue;

            var propName = ToPascalCase(column.Name);
            var fk = column.ForeignKeyExpression;

            if (fk is not null)
            {
                var refTable = FirstToken(fk.ReferenceTableName);
                if (refTable is not null && classNames.TryGetValue(refTable, out var refClassName))
                {
                    var fkClrType = MapSqlTypeToClr(column.Type!.Value, column.IsNull);

                    if (fkClrType.TrimEnd('?') == "string" && column.Size is > 0)
                        sb.AppendLine($"    [Size({column.Size.Value})]");
                    sb.AppendLine($"    [ForeignKey(typeof({refClassName}))]");
                    sb.AppendLine($"    public {fkClrType} {propName} {{ get; set; }}");
                    sb.AppendLine();

                    // Derive nav property name by stripping trailing "Id" from the FK column
                    // (PersonDetailId -> PersonDetail, CountryId -> Country, BillingAddressId -> BillingAddress)
                    var navName = propName.EndsWith("Id", StringComparison.Ordinal) && propName.Length > 2
                        ? propName[..^2]
                        : refClassName;

                    navProperties.Add((refClassName, navName));
                    continue;
                }
            }

            var scalarType = MapSqlTypeToClr(column.Type!.Value, column.IsNull);
            if (scalarType.TrimEnd('?') == "string" && column.Size is > 0)
                sb.AppendLine($"    [Size({column.Size.Value})]");
            if (column.DefaultExpression is not null)
            {
                sb.AppendLine("    [AutoGenerated]");
            }
            sb.AppendLine($"    public {scalarType} {propName} {{ get; set; }}");
        }

        if (navProperties.Count > 0)
        {
            sb.AppendLine();
            foreach (var nav in navProperties)
                sb.AppendLine($"    public {nav.Type}? {nav.Name} {{ get; set; }}");
        }

        if (reverseReferences.TryGetValue(table.Name, out var referencing))
        {
            var seenPropertyNames = new HashSet<string>();
            sb.AppendLine();

            foreach (var (referencingTable, _) in referencing)
            {
                if (options.ExcludeFromReverseNavigation.Contains(referencingTable))
                    continue;

                if (!classNames.TryGetValue(referencingTable, out var refClassName))
                    continue;

                var collectionPropName = Pluralize(refClassName);
                if (!seenPropertyNames.Add(collectionPropName))
                    continue; // avoid duplicate property if multiple FK columns hit the same table

                sb.AppendLine("    [RemoveCascade]");
                sb.AppendLine($"    public List<{refClassName}> {collectionPropName} {{ get; set; }} = new();");
            }
        }

        sb.AppendLine("}");
        return (className, sb.ToString());
    }

    // ---------------- Naming helpers ----------------

    private static string ToClassName(string tableName) => Singularize(ToPascalCase(tableName));

    private static string ToPascalCase(string name)
    {
        var parts = name.Split(new[] { '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var part in parts)
            sb.Append(char.ToUpperInvariant(part[0])).Append(part.Length > 1 ? part[1..] : string.Empty);
        return sb.ToString();
    }

    private static string Singularize(string name)
    {
        if (name.EndsWith("ies", StringComparison.Ordinal))
            return name[..^3] + "y";
        if (name.EndsWith("ses", StringComparison.Ordinal) || name.EndsWith("xes", StringComparison.Ordinal))
            return name[..^2];
        if (name.EndsWith("s", StringComparison.Ordinal) && !name.EndsWith("ss", StringComparison.Ordinal))
            return name[..^1];
        return name;
    }

    private static string Pluralize(string name)
    {
        if (name.EndsWith("y", StringComparison.Ordinal) && name.Length > 1 &&
            !"aeiouAEIOU".Contains(name[^2]))
            return name[..^1] + "ies";

        if (name.EndsWith("s", StringComparison.Ordinal) || name.EndsWith("x", StringComparison.Ordinal) ||
            name.EndsWith("ch", StringComparison.Ordinal) || name.EndsWith("sh", StringComparison.Ordinal))
            return name + "es";

        return name + "s";
    }

    private static string? FirstToken(string? commaSeparated) =>
        string.IsNullOrWhiteSpace(commaSeparated)
            ? null
            : commaSeparated.Split(", ", StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    // ---------------- Type mapping ----------------

    private static string MapSqlTypeToClr(SqlDbType type, bool isNullable)
    {
        var clr = type switch
        {
            SqlDbType.Int => "int",
            SqlDbType.BigInt => "long",
            SqlDbType.SmallInt => "short",
            SqlDbType.TinyInt => "byte",
            SqlDbType.Bit => "bool",
            SqlDbType.Decimal or SqlDbType.Money or SqlDbType.SmallMoney => "decimal",
            SqlDbType.Float => "double",
            SqlDbType.Real => "float",
            SqlDbType.UniqueIdentifier => "Guid",
            SqlDbType.DateTime or SqlDbType.DateTime2 or SqlDbType.SmallDateTime or SqlDbType.Date => "DateTime",
            SqlDbType.DateTimeOffset => "DateTimeOffset",
            SqlDbType.Time => "TimeSpan",
            SqlDbType.VarBinary or SqlDbType.Binary or SqlDbType.Image => "byte[]",
            SqlDbType.Char or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.NVarChar
                or SqlDbType.Text or SqlDbType.NText => "string",
            _ => "string"
        };

        var isReferenceType = clr is "string" or "byte[]";

        if (!isReferenceType && isNullable)
            return clr + "?";

        if (isReferenceType && clr == "string" && isNullable)
            return "string?";

        return clr;
    }
}