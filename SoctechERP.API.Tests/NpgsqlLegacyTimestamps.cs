using System.Runtime.CompilerServices;

namespace SoctechERP.API.Tests;

internal static class NpgsqlLegacyTimestamps
{
    // Matches SoctechERP.API/Program.cs so test timestamps use the same Npgsql mapping.
    [ModuleInitializer]
    internal static void Enable()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    }
}
