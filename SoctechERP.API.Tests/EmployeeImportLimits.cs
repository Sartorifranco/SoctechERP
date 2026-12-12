namespace SoctechERP.API.Tests;

/// <summary>
/// Caps the employee import and list must enforce. These values are the fix contract.
/// </summary>
public static class EmployeeImportLimits
{
    public const int MaxRows = 500;
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxPageSize = 100;
}
