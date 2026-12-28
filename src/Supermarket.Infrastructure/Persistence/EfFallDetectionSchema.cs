using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;
namespace Supermarket.Infrastructure.Persistence;

/// <summary>Shared AI incident evidence schema through V30; fail closed before reading or writing incompatible columns.</summary>
public sealed class EfFallDetectionSchema(AppDbContext db) : IFallDetectionSchema
{
    public async Task<bool> Ready(CancellationToken ct)
    {
        var ready = await db.Database.SqlQueryRaw<int>("""
            SELECT CASE WHEN OBJECT_ID(N'dbo.IncidentDetection',N'U') IS NOT NULL
                AND COL_LENGTH(N'dbo.IncidentDetection',N'detector_code') IS NULL
                AND COL_LENGTH(N'dbo.IncidentDetection',N'detection_method')>=60
                AND COL_LENGTH(N'dbo.MonitoringRule',N'incident_type_id') IS NOT NULL
                AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.IncidentDetection')
                    AND name=N'track_id' AND is_nullable=1)
                AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.Incident')
                    AND name=N'CK_Incident_Source' AND definition LIKE N'%AI_DETECTION%'
                    AND is_disabled=0 AND is_not_trusted=0)
                AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.IncidentDetection')
                    AND name=N'CK_IncidentDetection_Method' AND definition LIKE N'%SPILL%' AND definition LIKE N'%OBSTRUCTION%'
                    AND is_disabled=0 AND is_not_trusted=0)
                THEN 1 ELSE 0 END AS Value
            """).SingleAsync(ct);
        return ready == 1;
    }
}
