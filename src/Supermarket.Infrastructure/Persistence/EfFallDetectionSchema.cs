using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;
namespace Supermarket.Infrastructure.Persistence;

/// <summary>FALLEN_PERSON objects from migration 20261203_01; without them the fall path stays off and nothing else changes.</summary>
public sealed class EfFallDetectionSchema(AppDbContext db) : IFallDetectionSchema
{
    public async Task<bool> Ready(CancellationToken ct)
    {
        var ready = await db.Database.SqlQueryRaw<int>("""
            SELECT CASE WHEN OBJECT_ID(N'dbo.IncidentDetection',N'U') IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.Incident')
                    AND name=N'CK_Incident_Source' AND definition NOT LIKE N'%AI_DETECTION%')
                THEN 1 ELSE 0 END AS Value
            """).SingleAsync(ct);
        return ready == 1;
    }
}
