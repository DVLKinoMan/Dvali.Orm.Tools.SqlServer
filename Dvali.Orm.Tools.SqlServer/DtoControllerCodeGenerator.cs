using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Dvali.Orm.Tools.SqlServer;

internal static class DtoControllerCodeGenerator
{
    private static readonly Regex EntityPattern = new(
        @"\bclass\s+(?<name>\w+)\s*:\s*(?:[\w.]+\.)?DvlSqlEntityBase\s*<\s*(?<id>[^>]+)\s*>",
        RegexOptions.CultureInvariant);

    public static async Task GenerateAsync(string entityProjectDirectory, string startupProjectDirectory,
        string dtoProjectDirectory, string? dtoFolder, EndpointSelection? selection = null)
    {
        var entityDirectory = FindEntitiesDirectory(entityProjectDirectory);
        var entities = ReadEntities(entityDirectory, entityProjectDirectory);
        if (entities.Count == 0)
            throw new InvalidOperationException($"No eligible classes deriving from DvlSqlEntityBase<TId> were found under '{entityDirectory}'; MigrationHistory is excluded.");

        var relativeFolder = string.IsNullOrWhiteSpace(dtoFolder) ? "Features/DtoCommands" : dtoFolder.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dtoDirectory = Path.GetFullPath(relativeFolder, dtoProjectDirectory);
        if (!IsWithin(dtoProjectDirectory, dtoDirectory))
            throw new ArgumentException("The DTO folder must be inside the DTO project.", nameof(dtoFolder));

        Directory.CreateDirectory(dtoDirectory);
        var rootNamespace = await GetRootNamespaceAsync(dtoProjectDirectory);
        var dtoNamespace = GetNamespace(rootNamespace, dtoProjectDirectory, dtoDirectory);

        foreach (var entity in entities)
        {
            var dtoName = $"{entity.Name}Dto";
            var dtoPath = Path.Combine(dtoDirectory, $"{dtoName}.cs");
            if (!File.Exists(dtoPath))
            {
                await File.WriteAllTextAsync(dtoPath, GenerateDto(entity, entities, dtoName, dtoNamespace));
                Console.WriteLine($"  wrote {dtoPath}");
            }
            else
            {
                Console.WriteLine($"  exists {dtoPath}");
            }

            var controllerName = $"{entity.Name}DtoController";
            var controllerDirectory = Path.Combine(startupProjectDirectory, "Controllers");
            Directory.CreateDirectory(controllerDirectory);
            var controllerPath = Path.Combine(controllerDirectory, $"{controllerName}.cs");
            if (!File.Exists(controllerPath))
            {
                await File.WriteAllTextAsync(controllerPath,
                    GenerateController(entity, dtoName, dtoNamespace, controllerName, startupProjectDirectory, selection));
                Console.WriteLine($"  wrote {controllerPath}");
            }
            else
            {
                Console.WriteLine($"  exists {controllerPath}" +
                    (selection is null ? string.Empty : " (not changed: --open and --authorize were NOT applied)"));
            }
        }
    }

    private static List<EntityModel> ReadEntities(string entitiesDirectory, string projectDirectory)
    {
        var (globalUsings, declaredTypes) = GetProjectTypesAndGlobalUsings(projectDirectory);
        var entities = new List<EntityModel>();
        foreach (var file in Directory.GetFiles(entitiesDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();

            foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var baseType = declaration.BaseList?.Types.FirstOrDefault()?.Type.ToString();
                var match = EntityPattern.Match($"class {declaration.Identifier.ValueText} : {baseType}");
                if (match.Success && !MigrationRunner.IsHistoryEntity(match.Groups["name"].Value))
                {
                    var id = match.Groups["id"].Value.Trim();
                    var namespaces = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToArray();
                    var namespaceName = string.Join(".", namespaces.Select(item => item.Name.ToString()));
                    var usings = globalUsings.Concat(root.Usings.Where(item => item.GlobalKeyword.RawKind == 0))
                        .Concat(namespaces.SelectMany(item => item.Usings)).ToArray();
                    var imports = usings.Select(item => item.WithGlobalKeyword(default).NormalizeWhitespace().ToFullString())
                        .Concat(new[] { "using System;", "using System.Collections.Generic;" })
                        .Distinct(StringComparer.Ordinal).ToArray();
                    var visibleNamespaces = usings.Where(item => item.Alias is null && item.StaticKeyword.RawKind == 0 && item.Name is not null)
                        .Select(item => item.Name!.WithoutTrivia().ToString().Replace("global::", string.Empty, StringComparison.Ordinal))
                        .ToHashSet(StringComparer.Ordinal);
                    var aliases = usings.Where(item => item.Alias is not null && item.Name is not null)
                        .GroupBy(item => item.Alias!.Name.Identifier.ValueText, StringComparer.Ordinal)
                        .ToDictionary(group => group.Key, group => group.Last().Name!.WithoutTrivia().ToString(), StringComparer.Ordinal);
                    var properties = declaration.Members.OfType<PropertyDeclarationSyntax>()
                        .Where(property => property.Modifiers.Any(modifier => modifier.RawKind == (int)SyntaxKind.PublicKeyword))
                        .ToArray();
                    entities.Add(new EntityModel(declaration.Identifier.ValueText, id, namespaceName, imports, visibleNamespaces, aliases, declaredTypes, properties));
                }
            }
        }

        var duplicate = entities.GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multiple entity classes named '{duplicate.Key}' were found under '{entitiesDirectory}'.");
        return entities;
    }

    private static string GenerateDto(EntityModel entity, IReadOnlyCollection<EntityModel> entities, string dtoName, string? dtoNamespace)
    {
        var source = new StringBuilder();
        var imports = new HashSet<string>(entity.Imports, StringComparer.Ordinal) { "using DvlSql.Domain;" };
        if (!string.IsNullOrWhiteSpace(entity.Namespace) &&
            !string.Equals(entity.Namespace, dtoNamespace, StringComparison.Ordinal))
            imports.Add($"using {entity.Namespace};");
        foreach (var import in imports)
            source.AppendLine(import);
        source.AppendLine();
        if (!string.IsNullOrWhiteSpace(dtoNamespace))
        {
            source.AppendLine($"namespace {dtoNamespace};");
            source.AppendLine();
        }
        source.AppendLine($"public class {dtoName} : DvlCommandDtoBase<{entity.Name}>");
        source.AppendLine("{");
        var rewriter = new DtoTypeRewriter(entities, entity);
        foreach (var property in entity.Properties)
        {
            var type = rewriter.Visit(property.Type) ?? throw new InvalidOperationException($"Could not rewrite the type of '{entity.Name}.{property.Identifier.ValueText}'.");
            source.AppendLine($"    public {type} {property.Identifier.Text} {{ get; set; }}");
        }
        source.AppendLine("}");
        return source.ToString();
    }

    private static string GenerateController(EntityModel entity, string dtoName, string? dtoNamespace,
        string controllerName, string startupProjectDirectory, EndpointSelection? selection)
    {
        var controllerNamespace = GetStartupNamespace(startupProjectDirectory);
        controllerNamespace = string.IsNullOrWhiteSpace(controllerNamespace) ? "Controllers" : $"{controllerNamespace}.Controllers";
        var source = new StringBuilder();
        source.AppendLine("using Dvali.Orm;");
        source.AppendLine("using Dvali.Orm.SqlServer.Api;");
        source.AppendLine("using DvlSql.Domain;");
        source.AppendLine("using Microsoft.AspNetCore.Mvc;");
        if (!string.IsNullOrWhiteSpace(entity.Namespace))
            source.AppendLine($"using {entity.Namespace};");
        if (!string.IsNullOrWhiteSpace(dtoNamespace) && !string.Equals(dtoNamespace, controllerNamespace, StringComparison.Ordinal))
            source.AppendLine($"using {dtoNamespace};");
        source.AppendLine();
        source.AppendLine($"namespace {controllerNamespace};");
        source.AppendLine();
        source.AppendLine("[ApiController]");
        source.AppendLine("[Route(\"[controller]\")]");
        source.AppendLine($"public class {controllerName}(ICommandDtoRepository<{dtoName}, {entity.Name}, {entity.IdType}> repository)");
        source.AppendLine($"    : {(selection is null ? "DvlControllerDtoBase" : "DvlEndpointsControllerDtoBase")}<{dtoName}, {entity.Name}, {entity.IdType}>(repository)"
                          + string.Concat(selection?.Interfaces.Select(name => $", {name}") ?? Array.Empty<string>()));
        source.AppendLine("{");
        foreach (var (_, propertySource) in selection?.RoleProperties ?? Array.Empty<(string, string)>())
            source.AppendLine($"    {propertySource}");
        source.AppendLine("}");
        return source.ToString();
    }

    private static (UsingDirectiveSyntax[] GlobalUsings, IReadOnlySet<string> DeclaredTypes) GetProjectTypesAndGlobalUsings(string projectDirectory)
    {
        var result = new List<UsingDirectiveSyntax>();
        var declaredTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var parts = Path.GetRelativePath(projectDirectory, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                  part.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                                  part.Equals(".vs", StringComparison.OrdinalIgnoreCase)))
                continue;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetCompilationUnitRoot();
            result.AddRange(root.Usings.Where(item => item.GlobalKeyword.RawKind != 0));
            foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                         .Where(item => !item.Ancestors().OfType<BaseTypeDeclarationSyntax>().Any()))
            {
                var name = string.Join(".", declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                    .Reverse().Select(item => item.Name.ToString()).Append(declaration.Identifier.ValueText));
                declaredTypes.Add(name);
            }
        }
        return (result.ToArray(), declaredTypes);
    }

    private static string FindEntitiesDirectory(string projectDirectory)
    {
        var entities = Path.Combine(projectDirectory, "Entities");
        return Directory.Exists(entities) ? entities : projectDirectory;
    }

    private static async Task<string> GetRootNamespaceAsync(string projectDirectory)
    {
        var projectFile = Directory.GetFiles(projectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (projectFile is null) return Path.GetFileName(projectDirectory);
        var match = Regex.Match(await File.ReadAllTextAsync(projectFile), @"<RootNamespace>([^<]+)</RootNamespace>", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension(projectFile);
    }

    private static string GetNamespace(string rootNamespace, string projectDirectory, string folderDirectory)
    {
        var relative = Path.GetRelativePath(projectDirectory, folderDirectory);
        if (relative == ".") return rootNamespace;
        var suffix = relative.Replace(Path.DirectorySeparatorChar, '.').Replace(Path.AltDirectorySeparatorChar, '.');
        return string.IsNullOrWhiteSpace(rootNamespace) ? suffix : $"{rootNamespace}.{suffix}";
    }

    private static string GetStartupNamespace(string startupProjectDirectory)
    {
        var projectFile = Directory.GetFiles(startupProjectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (projectFile is null) return Path.GetFileName(startupProjectDirectory);
        var match = Regex.Match(File.ReadAllText(projectFile), @"<RootNamespace>([^<]+)</RootNamespace>", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension(projectFile);
    }

    private static bool IsWithin(string root, string target)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        return fullTarget.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            fullTarget.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DtoTypeRewriter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, string> _simpleNames;
        private readonly Dictionary<string, string> _qualifiedNames;
        private readonly IReadOnlyDictionary<string, string> _aliases;
        private readonly IReadOnlySet<string> _declaredTypes;
        private readonly IReadOnlySet<string> _visibleNamespaces;
        private readonly string _sourceNamespace;

        public DtoTypeRewriter(IEnumerable<EntityModel> entities, EntityModel source)
        {
            _simpleNames = entities.Where(entity => string.IsNullOrEmpty(entity.Namespace) ||
                    string.Equals(entity.Namespace, source.Namespace, StringComparison.Ordinal) ||
                    source.Namespace?.StartsWith(entity.Namespace + ".", StringComparison.Ordinal) == true ||
                    source.VisibleNamespaces.Contains(entity.Namespace))
                .ToDictionary(entity => entity.Name, entity => entity.Name + "Dto", StringComparer.Ordinal);
            _qualifiedNames = entities.ToDictionary(
                entity => string.IsNullOrEmpty(entity.Namespace) ? entity.Name : $"{entity.Namespace}.{entity.Name}",
                entity => entity.Name + "Dto", StringComparer.Ordinal);
            _aliases = source.Aliases;
            _declaredTypes = source.DeclaredTypes;
            _visibleNamespaces = source.VisibleNamespaces;
            _sourceNamespace = source.Namespace ?? string.Empty;
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (node.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax)
                return base.VisitIdentifierName(node);
            var name = node.Identifier.ValueText;
            string? dtoName;
            if (_aliases.TryGetValue(name, out var alias))
                _qualifiedNames.TryGetValue(NormalizeName(alias), out dtoName);
            else if (FindLocalType(name) is { } localType)
            {
                if (_qualifiedNames.TryGetValue(localType, out dtoName))
                    return SyntaxFactory.IdentifierName(dtoName).WithTriviaFrom(node);
                return SyntaxFactory.ParseName($"global::{localType}").WithTriviaFrom(node);
            }
            else
                _simpleNames.TryGetValue(name, out dtoName);
            return dtoName is null ? base.VisitIdentifierName(node) : SyntaxFactory.IdentifierName(dtoName).WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node)
        {
            var dtoName = node.Parent is QualifiedNameSyntax ? null : ResolveQualifiedName(node.ToString());
            return dtoName is null ? base.VisitQualifiedName(node) : SyntaxFactory.IdentifierName(dtoName).WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitAliasQualifiedName(AliasQualifiedNameSyntax node)
        {
            var dtoName = node.Parent is QualifiedNameSyntax ? null : ResolveQualifiedName(node.ToString());
            return dtoName is null ? base.VisitAliasQualifiedName(node) : SyntaxFactory.IdentifierName(dtoName).WithTriviaFrom(node);
        }

        private string? FindLocalType(string name)
        {
            var currentNamespace = _sourceNamespace;
            while (true)
            {
                var qualified = string.IsNullOrEmpty(currentNamespace) ? name : $"{currentNamespace}.{name}";
                if (_declaredTypes.Contains(qualified))
                    return qualified;
                if (currentNamespace.Length == 0)
                    return null;
                var dot = currentNamespace.LastIndexOf('.');
                currentNamespace = dot < 0 ? string.Empty : currentNamespace[..dot];
            }
        }

        private string? ResolveQualifiedName(string name)
        {
            var isGlobal = name.StartsWith("global::", StringComparison.Ordinal);
            name = NormalizeName(name);
            var dot = name.IndexOf('.');
            if (!isGlobal && dot > 0 && _aliases.TryGetValue(name[..dot], out var alias))
                name = NormalizeName(alias) + name[dot..];
            else if (!isGlobal)
            {
                var currentNamespace = _sourceNamespace;
                while (currentNamespace.Length > 0)
                {
                    if (_qualifiedNames.TryGetValue($"{currentNamespace}.{name}", out var localDto))
                        return localDto;
                    var lastDot = currentNamespace.LastIndexOf('.');
                    currentNamespace = lastDot < 0 ? string.Empty : currentNamespace[..lastDot];
                }
                foreach (var visibleNamespace in _visibleNamespaces)
                    if (_qualifiedNames.TryGetValue($"{visibleNamespace}.{name}", out var importedDto))
                        return importedDto;
            }
            return _qualifiedNames.TryGetValue(name, out var dtoName) ? dtoName : null;
        }

        private static string NormalizeName(string name) =>
            string.Concat(name.Where(character => !char.IsWhiteSpace(character)))
                .Replace("global::", string.Empty, StringComparison.Ordinal)
                .Replace("::", ".", StringComparison.Ordinal);
    }

    private sealed record EntityModel(string Name, string IdType, string? Namespace, string[] Imports,
        IReadOnlySet<string> VisibleNamespaces, IReadOnlyDictionary<string, string> Aliases,
        IReadOnlySet<string> DeclaredTypes, PropertyDeclarationSyntax[] Properties);
}
