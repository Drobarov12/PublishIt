using PublishIt.Core.Configuration;
using PublishIt.Core.Security;
using PublishIt.Database;

namespace PublishIt.Host;

/// <summary>Small command-line interface: <c>keys</c> prints the API keys, <c>migrate</c> applies migrations.</summary>
public static class Cli
{
    public static bool IsCommand(string arg) => arg is "keys" or "migrate" or "help" or "--help";

    public static async Task<int> RunAsync(WebApplication app, string command)
    {
        var options = app.Services.GetRequiredService<PublishItOptions>();
        try
        {
            switch (command)
            {
                case "keys":
                    StartupTasks.ThrowIfInvalid(options, app.Environment);
                    var keys = app.Services.GetRequiredService<ApiKeys>();
                    Console.WriteLine("anon key (public, safe for browsers and apps):");
                    Console.WriteLine(keys.AnonKey);
                    Console.WriteLine();
                    Console.WriteLine("service_role key (SECRET, servers only, bypasses RLS):");
                    Console.WriteLine(keys.ServiceRoleKey);
                    return 0;

                case "migrate":
                    StartupTasks.ThrowIfInvalid(options, app.Environment);
                    var applied = await app.Services.GetRequiredService<MigrationRunner>().RunAsync();
                    await app.Services.GetRequiredService<PlatformSettingsSync>().ApplyAsync();
                    Console.WriteLine($"Applied {applied} migration(s).");
                    return 0;

                default:
                    Console.WriteLine("Usage: PublishIt.Host [keys|migrate]");
                    Console.WriteLine("  (no command)  run the server");
                    Console.WriteLine("  keys          print the anon and service_role API keys");
                    Console.WriteLine("  migrate       apply platform migrations and exit");
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
