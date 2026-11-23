using Compass.Api.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Compass.Api.Storage.Sql;

/// <summary>
/// Command line: copies the JSON data files into SQL Server, then exits (the web site is not started).
/// <code>
/// dotnet Compass.Api.dll import-json [--from &lt;folder&gt;] [--dry-run]
/// </code>
/// Run it from the site folder: it reads the same settings as the site (appsettings.json, the environment's
/// appsettings.{Environment}.json, environment variables), so ConnectionStrings:Compass must point at the
/// database. It works before Compass:Storage:Provider is switched to SqlServer.
/// </summary>
public static class JsonImportCommand
{
    public const string Name = "import-json";

    public static async Task<int> RunAsync(string[] args)
    {
        string? from = null;
        var dryRun = false;
        var hostArgs = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--from" when i + 1 < args.Length: from = args[++i]; break;
                case "--from": return Usage("--from needs a folder.");
                case "--dry-run": dryRun = true; break;
                case "--help" or "-h" or "/?": return Usage(null);
                default: hostArgs.Add(args[i]); break; // e.g. --environment Production or --ConnectionStrings:Compass=...
            }
        }

        var builder = WebApplication.CreateBuilder(hostArgs.ToArray());
        var options = builder.Configuration.GetSection(CompassOptions.Section).Get<CompassOptions>() ?? new CompassOptions();
        var connectionString = builder.Configuration.GetConnectionString(StorageOptions.ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
            return Usage($"ConnectionStrings:{StorageOptions.ConnectionStringName} is not set for the '{builder.Environment.EnvironmentName}' " +
                         "environment (appsettings.{Environment}.json or the ConnectionStrings__Compass environment variable).");

        from ??= options.DataDirectory;
        var csb = new SqlConnectionStringBuilder(connectionString);
        Console.WriteLine($"Compass JSON → SQL Server import{(dryRun ? " (DRY RUN: nothing will be written)" : "")}");
        Console.WriteLine($"  Environment : {builder.Environment.EnvironmentName}");
        Console.WriteLine($"  Database    : {csb.InitialCatalog} on {csb.DataSource}");
        Console.WriteLine($"  JSON folder : {Path.GetFullPath(from)}");
        Console.WriteLine();

        var factory = new Factory(new DbContextOptionsBuilder<CompassDbContext>()
            .UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()).Options);
        try
        {
            await using var db = factory.CreateDbContext();
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
            if (pending.Count > 0)
            {
                if (!options.Storage.MigrateOnStartup)
                {
                    Console.WriteLine($"ERROR: the database is missing {pending.Count} migration(s): {string.Join(", ", pending)}. " +
                                      "Apply the migration script first (Compass:Storage:MigrateOnStartup is false).");
                    return 1;
                }
                Console.WriteLine("Creating or updating the database tables (empty tables; no data yet) ...");
                await db.Database.MigrateAsync();
            }
        }
        catch (SqlException ex)
        {
            Console.WriteLine($"ERROR: cannot reach the database: {ex.Message}");
            return 1;
        }

        var result = await new JsonImporter(factory, Console.Out).RunAsync(from, dryRun);
        ReportDocuments(from, options.DataDirectory);
        return result.Success ? 0 : 1;
    }

    /// <summary>Documents are not imported; they must be in the DataDirectory the site uses.</summary>
    private static void ReportDocuments(string from, string dataDirectory)
    {
        var source = Path.Combine(Path.GetFullPath(from), "documents");
        var target = Path.Combine(Path.GetFullPath(dataDirectory), "documents");
        var files = Directory.Exists(source) ? Directory.GetFiles(source) : [];
        Console.WriteLine();
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Documents: {files.Length} file(s) in {source}, which is the folder the site uses. Nothing to move.");
            return;
        }
        var missing = files.Count(f => !File.Exists(Path.Combine(target, Path.GetFileName(f))));
        Console.WriteLine(missing == 0
            ? $"Documents: all {files.Length} file(s) from {source} are also in {target} (the folder the site uses)."
            : $"NOTE: {missing} of {files.Length} document file(s) in {source} are not in {target}, the folder the site uses " +
              "(Compass:DataDirectory). Copy them there, or the invoice XML and attachments of those messages cannot be downloaded.");
    }

    private static int Usage(string? error)
    {
        if (error is not null) Console.WriteLine($"ERROR: {error}\n");
        Console.WriteLine("""
            Copies the Compass JSON data files (partners, customers, outbound, inbound, webhooks) into SQL Server.

              dotnet Compass.Api.dll import-json [--from <folder>] [--dry-run]

              --from <folder>  Folder with partners.json, customers.json, outbound.json, inbound.json, webhooks.json.
                               Default: Compass:DataDirectory from the settings.
              --dry-run        Check everything (inside a transaction that is rolled back); write nothing.

            Run it from the site folder so it uses the site's settings. The database comes from
            ConnectionStrings:Compass. The JSON files are only read. Records already in the database are skipped,
            so it is safe to run again.
            """);
        return error is null ? 0 : 2;
    }

    private sealed class Factory(DbContextOptions<CompassDbContext> options) : IDbContextFactory<CompassDbContext>
    {
        public CompassDbContext CreateDbContext() => new(options);
    }
}
