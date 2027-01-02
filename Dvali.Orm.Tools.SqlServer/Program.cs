using System.CommandLine;
using System.Diagnostics;
using System.Reflection;
using DvlSql.Expressions;
using DvlSql.Extensions;
using Dvali.Orm.Tools.SqlServer;
using DvlSql.SqlServer;

var migrationNameArgument = new Argument<string>("migration-name", "Name of the migration to generate");
var projectOption = new Option<string?>("--project", "Project directory; defaults to the current project");

var addMigrationCommand = new Command("add-migration", "Generate a migration from the current entity model")
{
    migrationNameArgument,
    projectOption
};
addMigrationCommand.SetHandler(async context =>
{
    var projectDirectory = FindProjectDirectory(context.ParseResult.GetValueForOption(projectOption));
    var entitiesDirectory = FindEntitiesDirectory(projectDirectory);
    var generatedDirectory = Path.Combine(projectDirectory, "Generated");
    await GenerateMigrationSourceAsync(projectDirectory, entitiesDirectory, generatedDirectory,
        context.ParseResult.GetValueForArgument(migrationNameArgument));
});

var deleteEntityOption = new Option<string>(new[] { "--entityname", "-entityname" }, "Entity class name") { IsRequired = true };
var deletePropertyOption = new Option<string>(new[] { "--propertyname", "-propertyname" }, "Property to remove") { IsRequired = true };
var deleteProjectOption = new Option<string?>("--project", "Project directory; defaults to the current project");
var deleteColumnCommand = new Command("delete-column-migration", "Remove an entity property and generate a column-drop migration")
{
    deleteEntityOption, deletePropertyOption, deleteProjectOption
};
deleteColumnCommand.SetHandler(async context =>
{
    var projectDirectory = FindProjectDirectory(context.ParseResult.GetValueForOption(deleteProjectOption));
    await GenerateMigrationSourceAsync(projectDirectory, FindEntitiesDirectory(projectDirectory),
        Path.Combine(projectDirectory, "Generated"), "DeleteColumn",
        context.ParseResult.GetValueForOption(deleteEntityOption)!, context.ParseResult.GetValueForOption(deletePropertyOption)!);
});

var codeFirstCommand = new Command("code-first", "Code-first database commands")
{
    addMigrationCommand, deleteColumnCommand
};

var migrationConnectionOption = new Option<string?>(new[] { "--connection", "-c" }, "SQL Server connection string; overrides application configuration");
var migrationConnectionNameOption = new Option<string?>("--connection-name", "Name in ConnectionStrings");
var migrationStartupOption = new Option<string?>("--startup-project", "Application project containing appsettings.json");
var migrationProjectOption = new Option<string?>("--project", "Project directory; defaults to the current project");
var migrationsCommand = new Command("migrations", "Apply pending database migrations")
{
    migrationConnectionOption,
    migrationConnectionNameOption,
    migrationStartupOption,
    migrationProjectOption
};
migrationsCommand.SetHandler(async context =>
{
    var projectDirectory = FindProjectDirectory(context.ParseResult.GetValueForOption(migrationProjectOption));
    var connection = ConnectionStringResolver.Resolve(context.ParseResult.GetValueForOption(migrationConnectionOption),
        context.ParseResult.GetValueForOption(migrationConnectionNameOption), projectDirectory,
        context.ParseResult.GetValueForOption(migrationStartupOption));
    await SyncDbContextFromEntitiesAsync(projectDirectory);
    await MigrationRunner.RunAsync(projectDirectory, connection);
});
var runCommand = new Command("run", "Run database operations")
{
    migrationsCommand
};

var connectionOption = new Option<string?>(new[] { "--connection", "-c" }, "SQL Server connection string; overrides application configuration");
var connectionNameOption = new Option<string?>("--connection-name", "Name in ConnectionStrings");
var startupOption = new Option<string?>("--startup-project", "Application project containing appsettings.json");
var outputOption = new Option<string?>(new[] { "--output", "-o" }, "Entity output directory; defaults to <project>/Entities");
var namespaceOption = new Option<string?>(new[] { "--namespace", "-n" }, "Namespace for generated entity classes");
var schemaNameOption = new Option<string>("--schema-name", "Schema whose tables are generated") { IsRequired = true };
var ignoredTablesOption = new Option<string[]>("--ignore-table", "Table names to exclude; accepts several names separated by spaces and can be repeated")
{
    AllowMultipleArgumentsPerToken = true
};
var dbFirstProjectOption = new Option<string?>("--project", "Project directory; defaults to the current project");

var dbFirstCommand = new Command("database-first", "Generate entity classes from a SQL Server database schema")
{
    connectionOption,
    connectionNameOption,
    startupOption,
    outputOption,
    namespaceOption,
    schemaNameOption,
    ignoredTablesOption,
    dbFirstProjectOption
};
dbFirstCommand.SetHandler(async context =>
{
    var projectDirectory = FindProjectDirectory(context.ParseResult.GetValueForOption(dbFirstProjectOption));
    var outputDirectory = context.ParseResult.GetValueForOption(outputOption);
    outputDirectory = string.IsNullOrWhiteSpace(outputDirectory)
        ? Path.Combine(projectDirectory, "Entities")
        : Path.GetFullPath(outputDirectory, projectDirectory);
    var namespaceName = context.ParseResult.GetValueForOption(namespaceOption);
    namespaceName = string.IsNullOrWhiteSpace(namespaceName)
        ? $"{await GetProjectRootNamespaceAsync(projectDirectory)}.{Path.GetFileName(outputDirectory)}"
        : namespaceName;

    await RunScaffoldAsync(
        projectDirectory,
        ConnectionStringResolver.Resolve(context.ParseResult.GetValueForOption(connectionOption),
            context.ParseResult.GetValueForOption(connectionNameOption), projectDirectory,
            context.ParseResult.GetValueForOption(startupOption)),
        outputDirectory,
        namespaceName,
        context.ParseResult.GetValueForOption(schemaNameOption)!,
        context.ParseResult.GetValueForOption(ignoredTablesOption) ?? Array.Empty<string>());
});

var controllersProjectOption = new Option<string?>("--project", "Project directory containing entity classes; defaults to the current project");
var controllersStartupProjectOption = new Option<string?>("--startup-project", "Application project where controllers are generated; defaults to --project");
var openEndpointsOption = new Option<string[]>("--open", "Endpoints to expose without a role: view, add, edit, delete")
{
    AllowMultipleArgumentsPerToken = true,
    Arity = ArgumentArity.OneOrMore
};
var authorizedEndpointsOption = new Option<string[]>("--authorize", "Endpoints to expose to a role: view, add, edit, delete; name other roles with \"edit=Admin,Manager\"")
{
    AllowMultipleArgumentsPerToken = true,
    Arity = ArgumentArity.OneOrMore
};
var addControllersCommand = new Command("add-controllers", "Generate or update custom controllers for entity classes")
{
    controllersProjectOption,
    controllersStartupProjectOption,
    openEndpointsOption,
    authorizedEndpointsOption
};
addControllersCommand.SetHandler(async context =>
{
    var entityProjectDirectory = FindProjectDirectory(context.ParseResult.GetValueForOption(controllersProjectOption));
    var startupProjectDirectory = FindProjectDirectory(
        context.ParseResult.GetValueForOption(controllersStartupProjectOption) ?? entityProjectDirectory);
    await ControllerCodeGenerator.GenerateAsync(FindEntitiesDirectory(entityProjectDirectory), startupProjectDirectory,
        EndpointSelection.Parse(
            context.ParseResult.GetValueForOption(openEndpointsOption),
            context.ParseResult.GetValueForOption(authorizedEndpointsOption)));
});

var dtoProjectOption = new Option<string?>("--project", "Project where DTO classes are generated; defaults to the startup project");
var dtoStartupProjectOption = new Option<string?>("--startup-project", "Application project where Controllers are generated; defaults to the entity project");
var dtoEntityProjectOption = new Option<string?>("--entity-project", "Project containing entity classes; defaults to the startup project");
var dtoFolderOption = new Option<string?>("--folder", "DTO folder relative to the DTO project; defaults to Features/DtoCommands");
var addDtoControllersCommand = new Command("add-dto-controllers", "Generate DTO classes and DTO controllers for entity classes")
{
    dtoProjectOption,
    dtoStartupProjectOption,
    dtoEntityProjectOption,
    dtoFolderOption,
    openEndpointsOption,
    authorizedEndpointsOption
};
addDtoControllersCommand.SetHandler(async context =>
{
    var entityProjectDirectory = FindProjectDirectory(context.ParseResult.GetValueForOption(dtoEntityProjectOption)
        ?? context.ParseResult.GetValueForOption(dtoStartupProjectOption));
    var startupProjectDirectory = FindProjectDirectory(
        context.ParseResult.GetValueForOption(dtoStartupProjectOption) ?? entityProjectDirectory);
    var dtoProjectDirectory = FindProjectDirectory(
        context.ParseResult.GetValueForOption(dtoProjectOption) ?? startupProjectDirectory);

    await DtoControllerCodeGenerator.GenerateAsync(
        entityProjectDirectory,
        startupProjectDirectory,
        dtoProjectDirectory,
        context.ParseResult.GetValueForOption(dtoFolderOption),
        EndpointSelection.Parse(
            context.ParseResult.GetValueForOption(openEndpointsOption),
            context.ParseResult.GetValueForOption(authorizedEndpointsOption)));
});

var rootCommand = new RootCommand("DvlSql SQL Server code-first and database-first tools")
{
    codeFirstCommand,
    runCommand,
    dbFirstCommand,
    addControllersCommand,
    addDtoControllersCommand
};
return await rootCommand.InvokeAsync(args.Length == 0 ? new[] { "--help" } : args);

static string FindProjectDirectory(string? requestedDirectory)
{
    var requestedPath = requestedDirectory ?? Environment.CurrentDirectory;
    var startDirectory = Path.GetFullPath(requestedPath);
    if (File.Exists(startDirectory) && Path.GetExtension(startDirectory).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        return Path.GetDirectoryName(startDirectory)!;
    if (!Directory.Exists(startDirectory))
        throw new DirectoryNotFoundException($"Project directory not found: {startDirectory}");

    for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
    {
        if (directory.GetFiles("*.csproj", SearchOption.TopDirectoryOnly).Length > 0)
            return directory.FullName;
    }

    var projectFiles = Directory.GetFiles(startDirectory, "*.csproj", SearchOption.AllDirectories)
        .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                       && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    if (projectFiles.Length == 1)
        return Path.GetDirectoryName(projectFiles[0])!;
    if (projectFiles.Length > 1)
        throw new InvalidOperationException(
            $"Multiple projects were found under '{startDirectory}'. Specify the target project with --project.");

    throw new DirectoryNotFoundException(
        $"No project file was found in '{startDirectory}' or its parent directories. Run the command from a project directory or specify --project.");
}

static async Task<string> GetProjectRootNamespaceAsync(string projectDirectory)
{
    var projectFile = Directory.GetFiles(projectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault()
        ?? throw new FileNotFoundException($"No project file found under '{projectDirectory}'.");
    using var process = new Process
    {
        StartInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = projectDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }
    };
    process.StartInfo.ArgumentList.Add("msbuild");
    process.StartInfo.ArgumentList.Add(projectFile);
    process.StartInfo.ArgumentList.Add("-getProperty:RootNamespace");
    process.StartInfo.ArgumentList.Add("-nologo");
    process.StartInfo.ArgumentList.Add("-verbosity:quiet");
    process.Start();
    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorTask = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    var output = (await outputTask).Trim();
    var error = (await errorTask).Trim();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"Could not determine the root namespace for '{projectFile}': {output}{Environment.NewLine}{error}");
    if (string.IsNullOrWhiteSpace(output))
        throw new InvalidOperationException($"The root namespace for '{projectFile}' is empty. Specify a namespace with --namespace.");
    return output;
}

static string FindEntitiesDirectory(string projectDirectory)
{
    var conventionalDirectory = Path.Combine(projectDirectory, "Entities");
    return Directory.Exists(conventionalDirectory) ? conventionalDirectory : projectDirectory;
}

static async Task GenerateMigrationSourceAsync(
    string projectDirectory,
    string entitiesFolder,
    string outputFolder,
    string migrationName,
    string? deleteEntity = null,
    string? deleteProperty = null)
{
    ArgumentException.ThrowIfNullOrWhiteSpace(migrationName);

    var snapshotPath = Path.Combine(outputFolder, "DatabaseModelSnapshot.cs");
    var hasSnapshot = File.Exists(snapshotPath);
    var usePluralTables = !hasSnapshot || HasPluralTableNaming(snapshotPath);
    if (deleteEntity is not null && !hasSnapshot)
        throw new InvalidOperationException("A database model snapshot is required to delete a column.");
    var currentTables = EntityCodeGenerator.GetOrderedTablesByDependencies(entitiesFolder, usePluralTables);
    var entityNamespace = GetEntityNamespace(entitiesFolder);
    var contextSource = DbContextCodeGenerator.Generate(
        currentTables.Select(table => table.AssociatedName ?? table.Name),
        entityNamespace,
        GetContextNamespace(entityNamespace),
        usePluralTables ? currentTables.ToDictionary(table => table.AssociatedName ?? table.Name, table => table.Name) : null);
    var timestamp = DateTime.UtcNow;
    var contextPath = Path.Combine(projectDirectory, "DbContext.cs");
    var contextFile = $"{GetGeneratedFileHeader(timestamp)}{Environment.NewLine}{contextSource}";
    if (!File.Exists(contextPath) || !(await File.ReadAllTextAsync(contextPath)).EndsWith($"{Environment.NewLine}{contextSource}", StringComparison.Ordinal))
    {
        await File.WriteAllTextAsync(contextPath, contextFile);
        Console.WriteLine($"  wrote {contextPath}");
    }
    var previousTables = File.Exists(snapshotPath)
        ? await LoadSnapshotExpressionsAsync(projectDirectory)
        : new List<DvlSqlCreateTableExpression>();
    var plan = deleteEntity is null ? null : DeleteColumnMigration.Prepare(projectDirectory, entitiesFolder, deleteEntity, deleteProperty!, previousTables, currentTables);
    var codeBuilder = new DvlSqlMsCodeBuilder("_transaction");
    var migrationBody = plan is null ? previousTables.GetMigrationCode(currentTables, codeBuilder) : DeleteColumnMigration.GenerateBody(plan, codeBuilder);
    if (plan is null && string.IsNullOrWhiteSpace(migrationBody))
    {
        Console.WriteLine("No model changes detected. No migration was generated.");
        return;
    }
    var className = $"Migration_{timestamp:yyyyMMddHHmmss}_{ToIdentifier(migrationName)}";
    var source = $$"""
                 {{GetGeneratedFileHeader(timestamp)}}

                 using System.Threading;
                 using System.Threading.Tasks;
                 using System.Data;
                 using DvlSql;
                 using DvlSql.Expressions;
                 {{(string.IsNullOrWhiteSpace(entityNamespace) ? "" : $"using {entityNamespace};")}}

                 public static class {{className}}
                 {
                     public static async Task ApplyAsync(IDvlSql _sql, CancellationToken cancellationToken = default)
                     {
                         var _transaction = await _sql.BeginTransactionAsync(cancellationToken);
                         try
                         {
                 {{Indent(migrationBody, 12)}}
                         }
                         catch (System.Exception migrationException)
                         {
                             try
                             {
                                 await _transaction.RollbackAsync(CancellationToken.None);
                             }
                             catch (System.Exception rollbackException)
                             {
                                 throw new System.AggregateException(migrationException, rollbackException);
                             }
                             throw;
                         }
                         await _transaction.CommitAsync(cancellationToken);
                     }
                 }
                 """;

    Directory.CreateDirectory(outputFolder);
    var outputPath = Path.Combine(outputFolder, $"{timestamp:yyyyMMddHHmmss}_{ToFileName(migrationName)}.cs");
    var snapshotSource = DvlSqlTableCreationCodeGenerator.Generate(currentTables, entityNamespace);
    var namingMarker = usePluralTables ? $"{DvlSqlTableCreationCodeGenerator.PluralTableNamingMarker}{Environment.NewLine}" : string.Empty;
    var snapshotFile = $"{GetGeneratedFileHeader(timestamp)}{Environment.NewLine}{namingMarker}{snapshotSource}";
    if (plan is null)
    {
        await File.WriteAllTextAsync(outputPath, source);
        await File.WriteAllTextAsync(snapshotPath, snapshotFile);
    }
    else
        DeleteColumnMigration.Apply(plan, outputPath, source, snapshotPath, snapshotFile);
    Console.WriteLine($"  wrote {outputPath}");
    Console.WriteLine($"  wrote {snapshotPath}");
}

static bool HasPluralTableNaming(string snapshotPath) =>
    File.Exists(snapshotPath) && File.ReadLines(snapshotPath).Contains(DvlSqlTableCreationCodeGenerator.PluralTableNamingMarker, StringComparer.Ordinal);

static async Task<List<DvlSqlCreateTableExpression>> LoadSnapshotExpressionsAsync(string projectDirectory)
{
    var projectFile = Directory.GetFiles(projectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
    if (projectFile is null)
        throw new FileNotFoundException($"No project file found under '{projectDirectory}'.");

    var build = new Process
    {
        StartInfo = new ProcessStartInfo("dotnet", $"build \"{projectFile}\" --nologo")
        {
            WorkingDirectory = projectDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }
    };
    build.Start();
    var standardOutput = build.StandardOutput.ReadToEndAsync();
    var standardError = build.StandardError.ReadToEndAsync();
    await build.WaitForExitAsync();
    if (build.ExitCode != 0)
        throw new InvalidOperationException($"Building project '{projectFile}' failed.{Environment.NewLine}{await standardOutput}{Environment.NewLine}{await standardError}");

    var assemblyName = Path.GetFileNameWithoutExtension(projectFile);
    var assemblyPath = Directory.GetFiles(Path.Combine(projectDirectory, "bin"), $"{assemblyName}.dll", SearchOption.AllDirectories)
        .OrderByDescending(File.GetLastWriteTimeUtc)
        .FirstOrDefault() ?? throw new FileNotFoundException($"Built assembly '{assemblyName}.dll' was not found.");
    var assembly = Assembly.LoadFrom(assemblyPath);
    var snapshotType = assembly?.GetType("DatabaseModelSnapshot");
    var method = snapshotType?.GetMethod("GetCreateTableExpressions", BindingFlags.Public | BindingFlags.Static);
    if (method?.Invoke(null, null) is List<DvlSqlCreateTableExpression> expressions)
        return expressions;

    throw new InvalidOperationException(
        "DatabaseModelSnapshot.cs exists, but its compiled DatabaseModelSnapshot.GetCreateTableExpressions() method was not found. Build the project and run the tool again.");
}

static string? GetEntityNamespace(string entitiesFolder)
{
    foreach (var filePath in Directory.GetFiles(entitiesFolder, "*.cs", SearchOption.AllDirectories))
    {
        var source = File.ReadAllText(filePath);
        if (!System.Text.RegularExpressions.Regex.IsMatch(
                source,
                @"\bclass\s+\w+\s*:\s*(?:[\w.]+\.)?DvlSqlEntityBase(?:\s*<[^>]+>)?(?=\s|,|\{)"))
            continue;

        var namespaceMatch = System.Text.RegularExpressions.Regex.Match(
            source,
            @"\bnamespace\s+([\w.]+)\s*[;{]");
        if (namespaceMatch.Success)
            return namespaceMatch.Groups[1].Value;
    }

    return null;
}

static string? GetContextNamespace(string? entitiesNamespace)
{
    const string entitiesSuffix = ".Entities";
    return entitiesNamespace?.EndsWith(entitiesSuffix, StringComparison.Ordinal) == true
        ? entitiesNamespace[..^entitiesSuffix.Length]
        : entitiesNamespace;
}

static async Task SyncDbContextFromEntitiesAsync(string projectDirectory)
{
    var entitiesFolder = FindEntitiesDirectory(projectDirectory);
    if (!Directory.Exists(entitiesFolder))
        return;

    var entityMatches = Directory.GetFiles(entitiesFolder, "*.cs", SearchOption.AllDirectories)
        .Select(filePath => System.Text.RegularExpressions.Regex.Match(
            File.ReadAllText(filePath),
            @"\bclass\s+(\w+)\s*:\s*(?:[\w.]+\.)?DvlSqlEntityBase(?:\s*<[^>]+>)?(?=\s|,|\{)"))
        .Where(match => match.Success)
        .ToArray();
    if (entityMatches.Length == 0)
        return;

    var entityNamespace = GetEntityNamespace(entitiesFolder);
    var usePluralTables = HasPluralTableNaming(Path.Combine(projectDirectory, "Generated", "DatabaseModelSnapshot.cs"));
    var tables = usePluralTables ? EntityCodeGenerator.GetOrderedTablesByDependencies(entitiesFolder, true) : null;
    var entityNames = tables is null
        ? entityMatches.Select(match => match.Groups[1].Value)
        : tables.Select(table => table.AssociatedName ?? table.Name);
    var source = DbContextCodeGenerator.Generate(
        entityNames,
        entityNamespace,
        GetContextNamespace(entityNamespace),
        tables?.ToDictionary(table => table.AssociatedName ?? table.Name, table => table.Name));
    var contextPath = Path.Combine(projectDirectory, "DbContext.cs");
    await File.WriteAllTextAsync(contextPath, $"{GetGeneratedFileHeader(DateTime.UtcNow)}{Environment.NewLine}{source}");
    Console.WriteLine($"  wrote {contextPath}");
}

static string ToIdentifier(string value)
{
    var identifier = new string(value.Where(char.IsLetterOrDigit).ToArray());
    if (identifier.Length == 0 || !char.IsLetter(identifier[0]) && identifier[0] != '_')
        identifier = $"Migration{identifier}";
    return identifier;
}

static string ToFileName(string value)
{
    var invalidCharacters = Path.GetInvalidFileNameChars().ToHashSet();
    var fileName = new string(value.Select(character => invalidCharacters.Contains(character) ? '_' : character).ToArray());
    return string.IsNullOrWhiteSpace(fileName) ? "Migration" : fileName;
}

static string Indent(string value, int spaces)
{
    var indentation = new string(' ', spaces);
    return string.Join(Environment.NewLine, value.Split('\n').Select(line => line.Length == 0 ? line : indentation + line.TrimEnd('\r')));
}

static string GetGeneratedFileHeader(DateTime generatedAtUtc)
{
    var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";
    return $"// <auto-generated />{Environment.NewLine}" +
           $"// Generated by Dvali.Orm.Tools.SqlServer (DvlSql SQL Server CLI) version {version}.{Environment.NewLine}" +
           $"// Generated at {generatedAtUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC.{Environment.NewLine}" +
           "// Changes to this file may be overwritten when the tool is run.";
}

static async Task RunScaffoldAsync(
    string projectDirectory,
    string connectionString,
    string outputFolder,
    string namespaceName,
    string schemaName,
    string[] ignoredTables)
{
    Console.WriteLine($"Reading schema '{schemaName}' (sqlserver)...");
    var tables = await SchemaReader.GetTablesAsync(connectionString, schemaName);
    if (tables.Count == 0)
        throw new InvalidOperationException($"No tables were found in schema '{schemaName}'. Check the --schema-name value and the database permissions.");

    var ignored = new HashSet<string>(ignoredTables, StringComparer.OrdinalIgnoreCase);
    tables = tables.Where(table => !ignored.Contains(table.Name)).ToList();

    var entities = EntityCodeGenerator.Generate(tables, new EntityGenerationOptions { Namespace = namespaceName });
    var contextSource = DbContextCodeGenerator.Generate(
        entities.Values.Select(entity => entity.ClassName),
        namespaceName,
        GetContextNamespace(namespaceName));
    Directory.CreateDirectory(outputFolder);

    foreach (var (_, (className, source)) in entities)
    {
        var filePath = Path.Combine(outputFolder, $"{className}.cs");
        await File.WriteAllTextAsync(filePath, $"{GetGeneratedFileHeader(DateTime.UtcNow)}{Environment.NewLine}{source}");
        Console.WriteLine($"  wrote {filePath}");
    }

    var contextPath = Path.Combine(projectDirectory, "DbContext.cs");
    await File.WriteAllTextAsync(contextPath, $"{GetGeneratedFileHeader(DateTime.UtcNow)}{Environment.NewLine}{contextSource}");
    Console.WriteLine($"  wrote {contextPath}");
}
