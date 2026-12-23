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
dotnet tool install --global Dvali.Orm.Tools.SqlServer --version 1.1.2 --add-source .\Dvali.Orm.Tools.SqlServer\nupkg
```

If the tool is already installed, use `dotnet tool update --global Dvali.Orm.Tools.SqlServer --version 1.1.2 --add-source .\Dvali.Orm.Tools.SqlServer\nupkg` instead.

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

By default, generated entities are written to `<project>/Entities`. Use `--ignore-schema` and `--ignore-table` to exclude schemas or tables; either option can be repeated.

### Generate a migration

With entity classes deriving from `DvlSqlEntityBase<TId>` under the project's `Entities` directory:

```powershell
dvali code-first add-migration InitialCreate --project .
```

The command writes migration code, a database model snapshot, and a `DbContext.cs` file into the project. Entity and property `[Name("...")]` attributes specify the SQL table and column names; the CLR class and property names are used in generated C#.

Review generated migrations before applying them, especially when an existing database or model snapshot is involved.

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
