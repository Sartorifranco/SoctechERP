using System.Runtime.CompilerServices;

namespace SoctechERP.Tests;

internal static class NpgsqlLegacyTimestamps
{
    [ModuleInitializer]
    internal static void Enable()
    {
        // Same switch Program.cs sets before the API touches Npgsql. The test
        // opens a connection while arranging the database, so it has to be on first.
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    }
}
