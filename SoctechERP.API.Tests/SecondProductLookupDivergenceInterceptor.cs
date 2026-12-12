using Microsoft.EntityFrameworkCore.Diagnostics;
using SoctechERP.API.Models;

namespace SoctechERP.API.Tests;

/// <summary>
/// A second materialization of the same product, between a control-flag check and the
/// stock update, reports the flag as not required. A fix that checks one instance and
/// then loads the product again must still refuse the controlled row.
/// </summary>
public sealed class SecondProductLookupDivergenceInterceptor : IMaterializationInterceptor
{
    private readonly Dictionary<Guid, int> _materializations = new();

    public bool Arm { get; set; }

    public void Reset() => _materializations.Clear();

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (!Arm || entity is not Product product)
            return entity;

        _materializations.TryGetValue(product.Id, out var seen);
        seen++;
        _materializations[product.Id] = seen;

        if (seen >= 2)
            product.RequiresConsumptionControl = false;

        return entity;
    }
}
