# Dvali.Orm.Tools.SqlServer

A .NET global tool for SQL Server workflows using DvlSql. It can scaffold entity classes from an existing database, generate and apply code-first migrations, and generate controllers for entity classes.

## Requirements

- .NET 8 SDK/runtime
- A SQL Server database for database-first scaffolding and migration execution
- A .NET project containing your entities for code-first commands

## Install

Install the released tool globally from NuGet:

```powershell
dotnet tool install --global Dvali.Orm.Tools.SqlServer
```

To install the package built from this repository, from the repository root:

```powershell
dotnet tool install --global Dvali.Orm.Tools.SqlServer --version 1.1.8 --add-source .\Dvali.Orm.Tools.SqlServer\nupkg
```

If the tool is already installed, use `dotnet tool update --global Dvali.Orm.Tools.SqlServer --version 1.1.8 --add-source .\Dvali.Orm.Tools.SqlServer\nupkg` instead. Rebuilding the target project alone does not update the global tool or its bundled DvlSql dependencies.

The executable is named `dvali`:

```text
dvali --help
```

## Connection strings

Database commands accept either `--connection` (or `-c`) or `--connection-name`. If neither is supplied, the tool reads configuration from the selected startup project (or the detected/current project): `appsettings.json`, `appsettings.{DOTNET_ENVIRONMENT}.json` (falling back to `ASPNETCORE_ENVIRONMENT` and then `Production`), and environment variables.

A connection can be supplied under `ConnectionStrings` or `DvlContextOptions:ConnectionString`. When multiple connection strings are configured, select one with `--connection-name`. Use `--startup-project` to point to a project directory or `.csproj` containing the application configuration.

## Commands

### Scaffold entities from a database

```powershell
dvali database-first --connection "Server=localhost;Database=AppDb;Trusted_Connection=True;TrustServerCertificate=True" --project . --output Entities --namespace MyApp.Entities
```

By default, generated entities are written to `<project>/Entities` and use the project's evaluated root namespace followed by `.Entities`. A custom output directory uses its final directory name as the suffix; `--namespace` overrides the generated namespace. Use `--ignore-schema` and `--ignore-table` to exclude schemas or tables; either option can be repeated.

### Generate a migration

With entity classes deriving from `DvlSqlEntityBase<TId>` under the project's `Entities` directory:

```powershell
dvali code-first add-migration InitialCreate --project .
```

The command writes migration code, a database model snapshot, and a `DbContext.cs` file into the project. If the model matches the snapshot, no migration is generated.

String properties default to `nvarchar(max)` (size `-1`). Add `[Size(20)]` from `DvlSql.Domain` version 1.0.2 or later to the entity project for `nvarchar(20)`; database-first scaffolding emits the attribute for bounded strings. String primary keys must have a bounded size because SQL Server cannot index `nvarchar(max)`:

```csharp
using DvlSql.Domain;

public class Product : DvlSqlEntityBase<string>
{
    [Size(32)]
    public override string Id { get => base.Id; set => base.Id = value; }
    [Size(20)]
    public string Name { get; set; } = "";
    public string? Description { get; set; } // nvarchar(max)
}
```

Existing snapshots with an unspecified size can produce a migration to `nvarchar(max)`; review it before applying.

New model snapshots automatically use plural table names: `Person` maps to `Persons`, `City` to `Cities`, and `[Name("PhoneNumber")]` to `PhoneNumbers`; already-plural names remain unchanged. Property-level `[Name]` attributes still specify exact column names. The convention is saved in the snapshot and used automatically for later migrations and the generated `DbContext`.

Existing legacy snapshots keep their original table naming; existing tables are not automatically renamed. Generating a migration does not inspect the database, so review generated migrations before applying them, especially if creating a snapshot for an existing database.

To remove an entity property and generate a matching column-drop migration:

```powershell
dvali code-first delete-column-migration --entityname Person --propertyname Name --project .
```

This operation requires an existing model snapshot and no other pending model changes.

### Apply migrations

```powershell
dvali run migrations --project . --startup-project . --connection-name DefaultConnection
```

Alternatively, pass `--connection "<connection-string>"` instead of `--connection-name`.

### Generate controllers

```powershell
dvali add-controllers --project . --startup-project ..\MyApp.Web
```

The entity project defaults to the current project; the startup project defaults to the entity project.

## Build and pack

Building from source requires sibling checkouts named `DvlSql2` and `DvlSql.Orm2`. The tool references their SQL Server, core, extensions, and Domain projects. Restore the tool project from the command line after cloning, including when using Visual Studio, so those referenced projects are restored.

From the repository root:

```powershell
dotnet restore .\Dvali.Orm.Tools.SqlServer\Dvali.Orm.Tools.SqlServer.csproj
dotnet build .\Dvali.Orm.Tools.SqlServer\Dvali.Orm.Tools.SqlServer.csproj -c Release
dotnet pack .\Dvali.Orm.Tools.SqlServer\Dvali.Orm.Tools.SqlServer.csproj -c Release
```

The NuGet package is written to `Dvali.Orm.Tools.SqlServer/nupkg`.
