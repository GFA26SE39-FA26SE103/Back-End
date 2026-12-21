using System;
using System.Collections.Generic;

namespace Supermarket.Infrastructure.Persistence.Scaffolded;

public partial class StaffingRequirement
{
    public Guid StaffingRequirementId { get; set; }

    public Guid RecommendationId { get; set; }

    public Guid ShiftId { get; set; }

    public DateOnly WorkDate { get; set; }

    public Guid ZoneId { get; set; }

    public Guid SpecialtyId { get; set; }

    public int RequiredStaff { get; set; }

    public Guid ApprovedBy { get; set; }

    public DateTime ApprovedAt { get; set; }

    public string Status { get; set; } = null!;
}
