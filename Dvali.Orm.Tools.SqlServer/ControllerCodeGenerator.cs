using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Dvali.Orm.Tools.SqlServer;

internal static class ControllerCodeGenerator
{
    private const string ControllerBase = "DvlControllerBase";
    private const string EndpointsControllerBase = "DvlEndpointsControllerBase";

    private static readonly Regex EntityPattern = new(
        @"\bclass\s+(?<name>\w+)\s*:\s*(?:[\w.]+\.)?DvlSqlEntityBase\s*<\s*(?<id>[^>]+)\s*>",
        RegexOptions.CultureInvariant);

    public static async Task GenerateAsync(string entitiesDirectory, string startupProjectDirectory,
        EndpointSelection? selection = null)
    {
        var entities = ReadEntities(entitiesDirectory);
        if (entities.Count == 0)
            throw new InvalidOperationException($"No eligible classes deriving from DvlSqlEntityBase<TId> were found under '{entitiesDirectory}'; MigrationHistory is excluded.");

        var controllerDirectory = Path.Combine(startupProjectDirectory, "Controllers");
        var sourceFiles = Directory.GetFiles(startupProjectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(startupProjectDirectory, file))
            .ToArray();

        foreach (var entity in entities)
        {
            var controllerName = $"{entity.Name}Controller";
            var existing = FindController(sourceFiles, controllerName);
            if (existing is not null)
            {
                var updatedSource = UpdateController(existing.Value.Source, controllerName, entity, selection);
                if (!string.Equals(updatedSource, existing.Value.Source, StringComparison.Ordinal))
                    await File.WriteAllTextAsync(existing.Value.Path, updatedSource);
                Console.WriteLine($"  updated {existing.Value.Path}");
                continue;
            }

            Directory.CreateDirectory(controllerDirectory);
            var controllerPath = Path.Combine(controllerDirectory, $"{controllerName}.cs");
            if (File.Exists(controllerPath))
                throw new IOException($"Cannot generate controller '{controllerName}': '{controllerPath}' already exists but does not declare that class.");

            var source = GenerateController(entity, controllerName, startupProjectDirectory, selection);
            await File.WriteAllTextAsync(controllerPath, source);
            Console.WriteLine($"  wrote {controllerPath}");
        }
    }

    private static List<EntityModel> ReadEntities(string entitiesDirectory)
    {
        if (!Directory.Exists(entitiesDirectory))
            throw new DirectoryNotFoundException($"Entities directory not found: {entitiesDirectory}");

        var entities = new List<EntityModel>();
        foreach (var file in Directory.GetFiles(entitiesDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            var namespaceMatch = Regex.Match(source, @"\bnamespace\s+([\w.]+)\s*[;{]", RegexOptions.CultureInvariant);
            foreach (Match match in EntityPattern.Matches(source))
            {
                if (MigrationRunner.IsHistoryEntity(match.Groups["name"].Value))
                    continue;

                entities.Add(new EntityModel(
                    match.Groups["name"].Value,
                    match.Groups["id"].Value.Trim(),
                    namespaceMatch.Success ? namespaceMatch.Groups[1].Value : null));
            }
        }

        var duplicate = entities.GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multiple entity classes named '{duplicate.Key}' were found under '{entitiesDirectory}'.");

        return entities;
    }

    private static (string Path, string Source)? FindController(IEnumerable<string> sourceFiles, string controllerName)
    {
        foreach (var file in sourceFiles)
        {
            var source = File.ReadAllText(file);
            var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetCompilationUnitRoot();
            if (root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Any(declaration => declaration.Identifier.ValueText == controllerName))
                return (file, source);
        }

        return null;
    }

    private static string UpdateController(string source, string controllerName, EntityModel entity,
        EndpointSelection? selection)
    {
        var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetCompilationUnitRoot();
        var declaration = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .FirstOrDefault(candidate => candidate.Identifier.ValueText == controllerName)
            ?? throw new InvalidOperationException($"Controller class '{controllerName}' was not found in its source file.");
        if (declaration.OpenBraceToken.IsMissing || declaration.CloseBraceToken.IsMissing)
            throw new InvalidOperationException($"Controller '{controllerName}' has no complete class body and cannot be updated.");

        var repositoryType = $"IDvlRepository<{entity.Name}, {entity.IdType}>";
        // Without a selection, a controller keeps the endpoints and roles it already has
        var selectsEndpoints = selection is not null ||
            declaration.BaseList?.Types.Any(type => GetTypeName(type) == EndpointsControllerBase) == true;
        var baseType = $"{(selectsEndpoints ? EndpointsControllerBase : ControllerBase)}<{entity.Name}, {entity.IdType}>";
        var retainedInterfaces = GetRetainedInterfaces(declaration, selection);
        var edits = new List<SourceEdit>();
        if (selection is not null)
            AddRolePropertyEdits(source, declaration, selection, edits);
        var primaryConstructor = declaration.ParameterList is not null;
        string repositoryName;
        string? primaryParameters = null;

        if (primaryConstructor)
        {
            (primaryParameters, repositoryName) = EnsureParameter(
                source,
                declaration.ParameterList!,
                repositoryType);

            foreach (var constructor in declaration.Members.OfType<ConstructorDeclarationSyntax>())
                AddPrimaryConstructorForwardingEdits(constructor, repositoryType, edits);
        }
        else
        {
            var constructors = declaration.Members.OfType<ConstructorDeclarationSyntax>().ToArray();
            if (constructors.Length == 0)
            {
                primaryConstructor = true;
                repositoryName = "repository";
                primaryParameters = $"({repositoryType} {repositoryName})";
            }
            else
            {
                repositoryName = string.Empty;
                foreach (var constructor in constructors)
                {
                    var parameter = EnsureConstructorParameter(constructor, repositoryType, edits);
                    repositoryName = parameter;
                    AddBaseConstructorEdits(constructor, parameter, edits);
                }

                if (!constructors.Any(constructor => constructor.Modifiers.Any(
                        modifier => modifier.RawKind == (int)SyntaxKind.PublicKeyword)))
                    AddPublicRepositoryConstructor(source, declaration, controllerName, repositoryType, edits);
            }
        }

        var classIndent = GetDeclarationIndentation(source, declaration);
        var newline = GetNewLine(source);
        var baseDeclaration = primaryConstructor ? $"{baseType}({repositoryName})" : baseType;
        var interfaceList = retainedInterfaces.Count == 0 ? string.Empty : $", {string.Join(", ", retainedInterfaces)}";
        var header = (primaryConstructor ? primaryParameters : string.Empty)
                     + newline + classIndent + "    : " + baseDeclaration + interfaceList
                     + newline + classIndent;
        edits.Add(new SourceEdit(
            declaration.Identifier.Span.End,
            declaration.OpenBraceToken.SpanStart - declaration.Identifier.Span.End,
            header));

        source = ApplyEdits(source, edits);
        source = EnsureControllerAttributes(source, controllerName);
        return EnsureUsings(source, entity.Namespace);
    }

    private static (string Parameters, string Name) EnsureParameter(
        string source,
        ParameterListSyntax parameterList,
        string parameterType)
    {
        var existing = parameterList.Parameters.FirstOrDefault(parameter => IsType(parameter.Type?.ToString(), parameterType));
        if (existing is not null)
            return (source.Substring(parameterList.SpanStart, parameterList.Span.Length), existing.Identifier.ValueText);

        var name = GetUniqueName(parameterList.Parameters.Select(parameter => parameter.Identifier.ValueText));
        var text = source.Substring(parameterList.SpanStart, parameterList.Span.Length);
        var closeParen = parameterList.CloseParenToken.SpanStart - parameterList.SpanStart;
        var separator = parameterList.Parameters.Count == 0 ? string.Empty : ", ";
        return (text.Insert(closeParen, $"{separator}{parameterType} {name}"), name);
    }

    private static string EnsureConstructorParameter(
        ConstructorDeclarationSyntax constructor,
        string parameterType,
        List<SourceEdit> edits)
    {
        var existing = constructor.ParameterList.Parameters.FirstOrDefault(parameter => IsType(parameter.Type?.ToString(), parameterType));
        if (existing is not null)
            return existing.Identifier.ValueText;

        var name = GetUniqueName(constructor.ParameterList.Parameters.Select(parameter => parameter.Identifier.ValueText));
        var separator = constructor.ParameterList.Parameters.Count == 0 ? string.Empty : ", ";
        edits.Add(new SourceEdit(
            constructor.ParameterList.CloseParenToken.SpanStart,
            0,
            $"{separator}{parameterType} {name}"));
        return name;
    }

    private static void AddPrimaryConstructorForwardingEdits(
        ConstructorDeclarationSyntax constructor,
        string repositoryType,
        List<SourceEdit> edits)
    {
        var constructorRepositoryName = EnsureConstructorParameter(constructor, repositoryType, edits);
        if (constructor.Initializer is null ||
            constructor.Initializer.ThisOrBaseKeyword.RawKind != (int)SyntaxKind.ThisKeyword)
            throw new InvalidOperationException("A controller with a primary constructor can only have explicit constructors that chain to another constructor.");

        AddThisArgument(constructor.Initializer, constructorRepositoryName, edits);
    }

    private static void AddBaseConstructorEdits(
        ConstructorDeclarationSyntax constructor,
        string repositoryName,
        List<SourceEdit> edits)
    {
        var initializer = constructor.Initializer;
        if (initializer is not null && initializer.ThisOrBaseKeyword.RawKind == (int)SyntaxKind.ThisKeyword)
        {
            AddThisArgument(initializer, repositoryName, edits);
            return;
        }

        var baseInitializer = $": base({repositoryName})";
        if (initializer is null)
            edits.Add(new SourceEdit(constructor.ParameterList.Span.End, 0, $" {baseInitializer}"));
        else
            edits.Add(new SourceEdit(initializer.SpanStart, initializer.Span.Length, baseInitializer));
    }

    private static void AddThisArgument(
        ConstructorInitializerSyntax initializer,
        string repositoryName,
        List<SourceEdit> edits)
    {
        if (initializer.ArgumentList.Arguments.Any(argument => argument.Expression.ToString() == repositoryName))
            return;

        var separator = initializer.ArgumentList.Arguments.Count == 0 ? string.Empty : ", ";
        edits.Add(new SourceEdit(initializer.ArgumentList.CloseParenToken.SpanStart, 0, $"{separator}{repositoryName}"));
    }

    private static void AddPublicRepositoryConstructor(
        string source,
        ClassDeclarationSyntax declaration,
        string controllerName,
        string repositoryType,
        List<SourceEdit> edits)
    {
        var constructors = declaration.Members.OfType<ConstructorDeclarationSyntax>().ToArray();
        var matching = constructors.FirstOrDefault(constructor =>
            constructor.ParameterList.Parameters.Count == 1 &&
            IsType(constructor.ParameterList.Parameters[0].Type?.ToString(), repositoryType));
        if (matching is not null)
        {
            var privateModifier = matching.Modifiers.FirstOrDefault(
                modifier => modifier.RawKind == (int)SyntaxKind.PrivateKeyword);
            if (privateModifier.RawKind != 0)
                edits.Add(new SourceEdit(privateModifier.SpanStart, privateModifier.Span.Length, "public"));
            else
                edits.Add(new SourceEdit(matching.Identifier.SpanStart, 0, "public "));
            return;
        }

        var newline = GetNewLine(source);
        var indentation = GetDeclarationIndentation(source, declaration);
        var closeBrace = declaration.CloseBraceToken.SpanStart;
        var constructorText = $"{newline}{indentation}    public {controllerName}({repositoryType} repository) : base(repository){newline}{indentation}    {{{newline}{indentation}    }}{newline}{indentation}";
        edits.Add(new SourceEdit(closeBrace, 0, constructorText));
    }

    private static void AddRolePropertyEdits(
        string source,
        ClassDeclarationSyntax declaration,
        EndpointSelection selection,
        List<SourceEdit> edits)
    {
        var added = string.Empty;
        foreach (var (name, propertySource) in selection.RoleProperties)
        {
            var existing = declaration.Members.OfType<PropertyDeclarationSyntax>()
                .FirstOrDefault(property => property.Identifier.ValueText == name);
            if (existing is not null)
                edits.Add(new SourceEdit(existing.SpanStart, existing.Span.Length, propertySource));
            else
                added += $"{GetNewLine(source)}{GetDeclarationIndentation(source, declaration)}    {propertySource}";
        }

        if (added.Length > 0)
            edits.Add(new SourceEdit(declaration.OpenBraceToken.Span.End, 0, added));
    }

    private static string GetTypeName(BaseTypeSyntax baseType) =>
        baseType.ToString().Split('(')[0].Trim().Split('<')[0].Split('.').Last();

    private static List<string> GetRetainedInterfaces(ClassDeclarationSyntax declaration, EndpointSelection? selection)
    {
        var retained = new List<string>(selection?.Interfaces ?? Array.Empty<string>());
        if (declaration.BaseList is null)
            return retained;

        foreach (var baseType in declaration.BaseList.Types)
        {
            var text = baseType.ToString();
            var typeName = GetTypeName(baseType);
            if (typeName is "ControllerBase" or "Controller" or ControllerBase or EndpointsControllerBase or "object")
                continue;
            if (selection is not null && EndpointSelection.IsEndpointInterface(typeName))
                continue;
            if (!typeName.StartsWith("I", StringComparison.Ordinal))
                throw new InvalidOperationException($"Controller '{declaration.Identifier.ValueText}' inherits from '{typeName}'. It must be removed or converted to an interface before adding DvlControllerBase.");
            retained.Add(text);
        }

        return retained;
    }

    private static string EnsureControllerAttributes(string source, string controllerName)
    {
        var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetCompilationUnitRoot();
        var declaration = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .First(candidate => candidate.Identifier.ValueText == controllerName);
        var attributes = declaration.AttributeLists.SelectMany(list => list.Attributes)
            .Select(attribute => attribute.Name.ToString().Split('.').Last().Replace("Attribute", string.Empty, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();
        if (!attributes.Contains("ApiController"))
            missing.Add("[ApiController]");
        if (!attributes.Contains("Route"))
            missing.Add("[Route(\"[controller]\")]");
        if (missing.Count == 0)
            return source;

        var insertionPoint = declaration.Modifiers.Count > 0
            ? declaration.Modifiers[0].SpanStart
            : declaration.Keyword.SpanStart;
        var indentation = GetIndentation(source, insertionPoint);
        var attributeText = string.Join(GetNewLine(source), missing.Select(attribute => indentation + attribute)) + GetNewLine(source);
        return source.Insert(insertionPoint, attributeText);
    }

    private static string EnsureUsings(string source, string? entityNamespace)
    {
        var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetCompilationUnitRoot();
        var declaration = root.DescendantNodes().OfType<ClassDeclarationSyntax>().First();
        var controllerNamespace = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .FirstOrDefault()?.Name.ToString();
        var required = new List<string> { "Dvali.Orm", "Dvali.Orm.SqlServer.Api", "Microsoft.AspNetCore.Mvc" };
        if (!string.IsNullOrWhiteSpace(entityNamespace) &&
            !string.Equals(entityNamespace, controllerNamespace, StringComparison.Ordinal))
            required.Add(entityNamespace);

        var existing = root.Usings.Select(usingDirective => usingDirective.Name?.ToString())
            .Where(name => name is not null)
            .ToHashSet(StringComparer.Ordinal);
        var missing = required.Where(name => !existing.Contains(name)).ToArray();
        if (missing.Length == 0)
            return source;

        var insertionPoint = root.Usings.Count > 0
            ? root.Usings[^1].FullSpan.End
            : root.Members.Count > 0 ? root.Members[0].FullSpan.Start : 0;
        var usingText = string.Join(GetNewLine(source), missing.Select(name => $"using {name};")) + GetNewLine(source);
        return source.Insert(insertionPoint, usingText);
    }

    private static string GenerateController(EntityModel entity, string controllerName, string startupProjectDirectory,
        EndpointSelection? selection)
    {
        var controllerNamespace = GetControllerNamespace(entity.Namespace, startupProjectDirectory);
        var source = new StringBuilder();
        source.AppendLine("using Dvali.Orm;");
        source.AppendLine("using Dvali.Orm.SqlServer.Api;");
        source.AppendLine("using Microsoft.AspNetCore.Mvc;");
        if (!string.IsNullOrWhiteSpace(entity.Namespace) &&
            !string.Equals(entity.Namespace, controllerNamespace, StringComparison.Ordinal))
            source.AppendLine($"using {entity.Namespace};");
        source.AppendLine();
        if (!string.IsNullOrWhiteSpace(controllerNamespace))
        {
            source.AppendLine($"namespace {controllerNamespace};");
            source.AppendLine();
        }
        source.AppendLine("[ApiController]");
        source.AppendLine("[Route(\"[controller]\")]");
        source.AppendLine($"public class {controllerName}(IDvlRepository<{entity.Name}, {entity.IdType}> repository)");
        source.AppendLine($"    : {(selection is null ? ControllerBase : EndpointsControllerBase)}<{entity.Name}, {entity.IdType}>(repository)"
                          + string.Concat(selection?.Interfaces.Select(name => $", {name}") ?? Array.Empty<string>()));
        source.AppendLine("{");
        foreach (var (_, propertySource) in selection?.RoleProperties ?? Array.Empty<(string, string)>())
            source.AppendLine($"    {propertySource}");
        source.AppendLine("}");
        return source.ToString();
    }

    private static string GetControllerNamespace(string? entityNamespace, string startupProjectDirectory)
    {
        var rootNamespace = entityNamespace;
        const string entitiesSuffix = ".Entities";
        if (rootNamespace?.EndsWith(entitiesSuffix, StringComparison.Ordinal) == true)
            rootNamespace = rootNamespace[..^entitiesSuffix.Length];
        rootNamespace ??= GetStartupNamespace(startupProjectDirectory);
        return string.IsNullOrWhiteSpace(rootNamespace) ? "Controllers" : $"{rootNamespace}.Controllers";
    }

    private static string GetStartupNamespace(string startupProjectDirectory)
    {
        var projectFile = Directory.GetFiles(startupProjectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (projectFile is not null)
        {
            var match = Regex.Match(File.ReadAllText(projectFile), @"<RootNamespace>([^<]+)</RootNamespace>", RegexOptions.CultureInvariant);
            if (match.Success)
                return match.Groups[1].Value.Trim();
            return Path.GetFileNameWithoutExtension(projectFile);
        }

        return Path.GetFileName(startupProjectDirectory);
    }

    private static bool IsBuildOutput(string root, string file)
    {
        var relativePath = Path.GetRelativePath(root, file);
        return relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                         part.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                         part.Equals(".vs", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsType(string? actualType, string expectedType) =>
        string.Equals(NormalizeType(actualType), NormalizeType(expectedType), StringComparison.Ordinal);

    private static string NormalizeType(string? type) =>
        Regex.Replace(type ?? string.Empty, @"\s+", string.Empty, RegexOptions.CultureInvariant)
            .Replace("global::", string.Empty, StringComparison.Ordinal);

    private static string GetUniqueName(IEnumerable<string> existingNames)
    {
        var names = existingNames.ToHashSet(StringComparer.Ordinal);
        var candidate = "repository";
        for (var suffix = 2; names.Contains(candidate); suffix++)
            candidate = $"repository{suffix}";
        return candidate;
    }

    private static string GetDeclarationIndentation(string source, ClassDeclarationSyntax declaration)
    {
        var position = declaration.Modifiers.Count > 0
            ? declaration.Modifiers[0].SpanStart
            : declaration.Keyword.SpanStart;
        return GetIndentation(source, position);
    }

    private static string GetIndentation(string source, int position)
    {
        var lineStart = source.LastIndexOf('\n', Math.Max(0, position - 1)) + 1;
        var index = lineStart;
        while (index < position && char.IsWhiteSpace(source[index]) && source[index] is not '\r' and not '\n')
            index++;
        return source[lineStart..index];
    }

    private static string GetNewLine(string source) => source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : Environment.NewLine;

    private static string ApplyEdits(string source, IEnumerable<SourceEdit> edits)
    {
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
            source = source.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        return source;
    }

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private sealed record EntityModel(string Name, string IdType, string? Namespace);
    private sealed record SourceEdit(int Start, int Length, string Text);
}
